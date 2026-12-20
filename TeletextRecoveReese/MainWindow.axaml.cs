using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using TeletextRecoveReese.Core;
using TeletextRecoveReese.Core.Vgb100;

namespace TeletextRecoveReese;

public partial class MainWindow : Window
{
    /// <summary>
    /// Coalesces disposable preview work so a capture callback cannot accumulate
    /// an unbounded Dispatcher queue while the UI is busy rendering.
    /// </summary>
    private sealed class LatestUiPreview<T>(Action<T> handler) where T : class
    {
        private readonly object _lock = new();
        private T? _pending;
        private bool _dispatchQueued;

        public void Post(T value)
        {
            lock (_lock)
            {
                _pending = value;
                if (_dispatchQueued) return;
                _dispatchQueued = true;
            }
            Dispatcher.UIThread.Post(Drain, DispatcherPriority.Render);
        }

        public void Clear()
        {
            lock (_lock)
                _pending = null;
        }

        private void Drain()
        {
            T? value;
            lock (_lock)
            {
                value = _pending;
                _pending = null;
            }

            try
            {
                if (value is not null)
                    handler(value);
            }
            finally
            {
                lock (_lock)
                {
                    if (_pending is not null)
                        Dispatcher.UIThread.Post(Drain, DispatcherPriority.Render);
                    else
                        _dispatchQueued = false;
                }
            }
        }
    }

    /// <summary>
    /// Builds a broadcast address/version index without constructing page grids.
    /// The raw packets remain in memory and are decoded only for the selected page.
    /// </summary>
    private sealed class BroadcastPacketIndexer(PageStore store)
    {
        private readonly PageInstance?[] _active = new PageInstance?[9];

        public void Feed(byte[] packet, int packetIndex)
        {
            if (packet.Length != 42) return;
            if (TeletextPacket.IsPadding(packet)) return;
            var low = Hamming.Decode84(packet[0]);
            var high = Hamming.Decode84(packet[1]);
            if (low.UncorrectableError || high.UncorrectableError) return;

            int mrag = low.Value | (high.Value << 4);
            int row = (mrag >> 3) & 0x1F;
            int magazineBits = mrag & 0x07;
            int magazine = magazineBits == 0 ? 8 : magazineBits;
            if (row == 0)
            {
                Finalize(magazine);
                var units = Hamming.Decode84(packet[2]);
                var tens = Hamming.Decode84(packet[3]);
                if (units.UncorrectableError || tens.UncorrectableError) return;

                var sub1Low = Hamming.Decode84(packet[4]);
                var sub1High = Hamming.Decode84(packet[5]);
                var sub2Low = Hamming.Decode84(packet[6]);
                var sub2High = Hamming.Decode84(packet[7]);
                bool badSubpage = sub1Low.UncorrectableError || sub1High.UncorrectableError
                    || sub2Low.UncorrectableError || sub2High.UncorrectableError;
                int subpage = badSubpage
                    ? 0
                    : ((sub1Low.Value | (sub1High.Value << 4))
                        | ((sub2Low.Value | (sub2High.Value << 4)) << 8)) & 0x3F7F;
                var instance = new PageInstance
                {
                    Magazine = magazine,
                    PageNumber = units.Value | (tens.Value << 4),
                    Subpage = subpage,
                };
                instance.BroadcastRowPacketIndices[0] = packetIndex;
                _active[magazine] = instance;
            }
            else if (row is >= 1 and <= 25 && _active[magazine] is { } instance)
            {
                instance.BroadcastRowPacketIndices[row] = packetIndex;
                if (row <= 24)
                    instance.RowsReceived.Add(row);
            }
        }

        public void FinalizeAll()
        {
            for (int magazine = 1; magazine <= 8; magazine++)
                Finalize(magazine);
        }

        private void Finalize(int magazine)
        {
            if (_active[magazine] is not { } instance) return;
            store.AddInstance(instance);
            _active[magazine] = null;
        }
    }

    private sealed class ToggleablePacketProgress(
        bool enabled,
        Action<IReadOnlyList<byte[]>> handler)
        : IVbiDecodedPacketProgress
    {
        private volatile bool _enabled = enabled;
        private readonly object _dispatchLock = new();
        private const int MaximumPendingPackets = 8192;
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(200);
        private readonly List<byte[]> _pending = new();
        private bool _dispatchQueued;

        public bool Enabled
        {
            get => _enabled;
            set
            {
                _enabled = value;
                if (value) return;
                lock (_dispatchLock)
                {
                    _pending.Clear();
                    System.Threading.Monitor.PulseAll(_dispatchLock);
                }
            }
        }

        public bool IsEnabled => _enabled;

        public void Report(IReadOnlyList<byte[]> value)
        {
            if (!_enabled) return;
            lock (_dispatchLock)
            {
                // Page assembly needs every packet, even when painting is slower
                // than decoding. Batch updates and apply backpressure rather than
                // dropping headers or body rows while the UI is busy.
                while (_enabled && _pending.Count >= MaximumPendingPackets)
                    System.Threading.Monitor.Wait(_dispatchLock);
                if (!_enabled) return;
                _pending.AddRange(value);
                if (_dispatchQueued) return;
                _dispatchQueued = true;
            }
            Dispatcher.UIThread.Post(ScheduleDrain, DispatcherPriority.Background);
        }

        private void ScheduleDrain() => DispatcherTimer.RunOnce(
            Drain, RefreshInterval, DispatcherPriority.Background);

        private void Drain()
        {
            byte[][] value;
            lock (_dispatchLock)
            {
                value = _pending.ToArray();
                _pending.Clear();
                System.Threading.Monitor.PulseAll(_dispatchLock);
            }

            if (_enabled && value.Length > 0)
                handler(value);

            lock (_dispatchLock)
            {
                if (_enabled && _pending.Count > 0)
                    ScheduleDrain();
                else
                    _dispatchQueued = false;
            }
        }
    }

    private static bool HasPreviewBody(TeletextPage page) =>
        page.RawRows.Skip(1).Take(24).Any(row => row is not null);

    private readonly PageStore _store = new();
    private readonly PageStore _squashStore = new();
    private static readonly byte[] EmptyT42Packet = new byte[TeletextPacket.Length];
    private readonly List<byte[]> _broadcastPackets = new();
    private int _broadcastRangeStartPacket;
    private int? _broadcastRangeEndPacketExclusive;
    private int? _broadcastRangeEndSampleHeaderPacket;
    private readonly List<byte[]> _squashPackets = new();
    private readonly HashSet<int> _deletedSquashPacketIndices = new();
    private readonly bool _loadLastSession;
    private readonly bool _startNewSession;

    private sealed record TeletextStreamIdentity(
        string? ServiceName,
        string? Date,
        string? FullDate,
        string? BroadcastStart,
        string? BroadcastEnd,
        string? CaptureCrc)
    {
        public static TeletextStreamIdentity Empty { get; } = new(null, null, null, null, null, null);
    }

    // Guards against SelectionChanged handlers firing (and re-triggering each other)
    // while we're populating combo boxes programmatically.
    private bool _suppressComboEvents;

    private TeletextPage _squashPage = new();
    private string? _squashFilePath;
    private string? _broadcastFilePath;
    private TeletextStreamIdentity _squashStreamIdentity = TeletextStreamIdentity.Empty;
    private TeletextStreamIdentity _broadcastStreamIdentity = TeletextStreamIdentity.Empty;
    private bool _squashDirty;
    private bool _broadcastFileOpen;
    private bool _broadcastHasAppliedRepairs;
    private bool _squashFileOpen;
    private bool _mosaicColorMode;
    private bool _structuralDirty;
    private bool _squashPaneEstablished;
    private bool _closeConfirmed;
    private bool _closeDialogOpen;
    private bool _broadcastReadOnlyExplanationShown;

    private sealed class HexNumericConverter(int digits, bool packedSubpage = false) : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            string text = value?.ToString()?.Trim() ?? string.Empty;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                text = text[2..];
            if (!int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int displayed))
                return AvaloniaProperty.UnsetValue;
            if (packedSubpage && (displayed & ~0x3F7F) != 0)
                return AvaloniaProperty.UnsetValue;
            int raw = packedSubpage
                ? (displayed & 0x7F) | ((displayed >> 1) & 0x1F80)
                : displayed;
            return (decimal)raw;
        }

        // NumericUpDown's TextConverter intentionally uses Convert for text -> value
        // and ConvertBack for value -> text (the reverse of a normal display binding).
        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is not decimal numeric) return string.Empty;
            int raw = decimal.ToInt32(numeric);
            int displayed = packedSubpage
                ? (raw & 0x7F) | ((raw & 0x1F80) << 1)
                : raw;
            return displayed.ToString($"X{digits}", CultureInfo.InvariantCulture);
        }

        public static int PackSubpage(decimal logicalValue)
        {
            int raw = decimal.ToInt32(logicalValue);
            return (raw & 0x7F) | ((raw & 0x1F80) << 1);
        }
    }

    private sealed class PageSnapshot
    {
        public byte[]?[] Rows { get; } = new byte[26][];
        public Cell[] HeaderPrefix { get; } = new Cell[8];
        public List<(byte[] RawPacket, int PacketIndex)> EnhancementPackets { get; } = new();
        public byte[]? FastextPacket { get; set; }
        public int FastextPacketIndex { get; set; } = -1;
    }

    private sealed record FastextFieldTag(int LinkIndex, bool IsSubpage);

    private sealed class PageHistory
    {
        public List<PageSnapshot> States { get; } = new();
        public int Position { get; set; }
        public int SavedPosition { get; set; }
    }

    private sealed class EnhancementListEntry(
        string text,
        int designationCode,
        int tripletNumber,
        EnhancementPacket? packet)
        : INotifyPropertyChanged
    {
        private bool _isHoverRelated;
        private bool _isSelected;

        public string Text { get; } = text;
        public int DesignationCode { get; } = designationCode;
        public int TripletNumber { get; } = tripletNumber;
        public EnhancementPacket? Packet { get; } = packet;
        public IBrush? HighlightBackground => _isHoverRelated
            ? new SolidColorBrush(Color.Parse("#70409050"))
            : null;

        public bool IsHoverRelated
        {
            get => _isHoverRelated;
            set
            {
                if (_isHoverRelated == value) return;
                _isHoverRelated = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HighlightBackground)));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly Dictionary<TeletextPage, PageHistory> _pageHistories = new();
    private readonly Dictionary<string, Bitmap> _toolbarIconBitmaps = new(StringComparer.Ordinal);
    private readonly List<EnhancementListEntry> _enhancementListEntries = new();
    private readonly Dictionary<(int DesignationCode, int TripletNumber), EnhancementListEntry>
        _enhancementEntriesByTriplet = new();
    private readonly HashSet<TeletextPage> _broadcastEnhancementsScanned = new();
    private readonly HashSet<TeletextPage> _broadcastFastextScanned = new();
    private PageInstance? _decodedBroadcastInstance;

    // Remembered while the application runs; every start enables live deconvolution.
    private bool _liveDeconvolutionEnabled = true;

    private sealed class SessionState
    {
        public string? BroadcastFilePath { get; set; }
        public string? SquashFilePath { get; set; }
        public SessionPagePreview? SquashPreview { get; set; }
        public SessionPagePreview? BroadcastPreview { get; set; }
        public int? BroadcastMagazine { get; set; }
        public int? BroadcastPage { get; set; }
        public int? BroadcastSubpage { get; set; }
        public int? BroadcastVersion { get; set; }
        public int? BroadcastRangeStartPacket { get; set; }
        public int? BroadcastRangeEndPacketExclusive { get; set; }
        public int? BroadcastRangeEndSampleHeaderPacket { get; set; }
        public int? SquashMagazine { get; set; }
        public int? SquashPage { get; set; }
        public int? SquashSubpage { get; set; }
        public string? GridFontFamily { get; set; }
        public int? GridFontWeight { get; set; }
        public int? GridFontSizePercent { get; set; }
        public double? GridFontThickness { get; set; }
        public bool? ShowX26EnhancementsSidebar { get; set; }
        public bool? ShowControlCodes { get; set; }
        public bool? ShowSquashControlCodes { get; set; }
        public bool? ShowBroadcastControlCodes { get; set; }
        public bool? ShowSquashSelectionBytes { get; set; }
        public bool? ShowBroadcastSelectionBytes { get; set; }
        public bool? ShowSquashDiacritics { get; set; }
        public bool? ShowBroadcastDiacritics { get; set; }
        public bool? SuppressFlash { get; set; }
        public bool? RevealConcealed { get; set; }
        public bool? ShowFastextCrcToolbar { get; set; }
        public bool? ToolbarOnBottom { get; set; }
        public string? VideoEncoder { get; set; }
        public double? VideoSecondsPerPage { get; set; }
        public bool? VideoAnimateFlash { get; set; }
        public int? VideoResolutionIndex { get; set; }
        public int? VideoAspectIndex { get; set; }
        public string? FfmpegPath { get; set; }
        public bool? ShowVideoBookmarks { get; set; }
        public List<RecentFileEntry> RecentFiles { get; set; } = new();
        public List<CaptureCardPreset> CustomCaptureCardPresets { get; set; } = new();
        public int CapturePresetDefaultsVersion { get; set; }
        public int? VbiExtraRoll { get; set; }
        public VbiTapeFormat? VbiTapeFormat { get; set; }
        public VbiDecodingMethod? VbiDecodingMethod { get; set; }
        public bool? VbiEqualizeLineLevels { get; set; }
        public bool? VbiAdvancedMode { get; set; }
        public string? LastCaptureCardPresetName { get; set; }
        public string? LastLiveCaptureInterface { get; set; }
        public int? LastLiveCaptureInput { get; set; }
        public ulong? LastLiveCaptureStandard { get; set; }
        public bool? ShowRawVbiPreview { get; set; }
        public bool? ShowVideoCapturePreview { get; set; }
        public bool? DisableLiveVbiVideoPreview { get; set; }
        public bool LinuxVbiAsyncModeRead { get; set; }
        public bool? LinkPaneNavigation { get; set; }
        public bool? LinkDoubleHeightCells { get; set; }
        public bool? ShowLiveDeconvolvedPage { get; set; }
        public bool? RecordRawVbiToDisk { get; set; }
        public LiveRawVbiStorage? LiveRawVbiStorageMode { get; set; }
        public bool? HostLiveVbiServer { get; set; }
        public int? LiveVbiServerPort { get; set; }
        public bool? KeepEmptyLiveCapturePackets { get; set; }
        public bool? AutoStopLiveCaptureOnNoTeletext { get; set; }
        public int? LiveCaptureNoTeletextTimeoutMinutes { get; set; }
        public string? DateDisplayOrder { get; set; }
        public string? CaptureNamingFormat { get; set; }
        public string? Theme { get; set; }
        public int? UiScalePercent { get; set; }
        public string? LastUsedFolderPath { get; set; }
    }

    private sealed class CaptureCardPreset
    {
        public string Name { get; set; } = string.Empty;
        public string Chipset { get; set; } = string.Empty;
        public string Interface { get; set; } = string.Empty;
        public double SampleRate { get; set; }
        public int LineLength { get; set; }
        public int LineStart { get; set; }
        public int LineStartEnd { get; set; }
        public string SampleType { get; set; } = "UInt8";
        public int FieldLines { get; set; }
        public int FieldRangeStart { get; set; }
        public int FieldRangeEnd { get; set; }
        public float StandardDeviationThreshold { get; set; } = 14;
        public float SignalLevelThreshold { get; set; } = 64;
        public float CriFcRangeThreshold { get; set; } = 28;
        public double CriFcConfidenceThreshold { get; set; } = 0.20;
        public bool IsBuiltIn { get; set; }
        public bool IsAutoDetected { get; set; }

        public override string ToString() => IsAutoDetected
            ? Name
            : IsBuiltIn ? Name : $"{Name} (Custom)";
    }

    private sealed class ToggleableDeconvolutionControl(
        bool enabled,
        int clockSearchLineCount) : IVbiDeconvolutionControl
    {
        private int _enabled = enabled ? 1 : 0;
        private readonly int[] _clockSearchOffsets =
            new int[Math.Max(clockSearchLineCount, 1)];
        private readonly double[] _manualPacketSpanSamples =
            Enumerable.Repeat(-1.0, Math.Max(clockSearchLineCount, 1)).ToArray();
        private readonly int[] _lineDecodingEnabled =
            Enumerable.Repeat(1, Math.Max(clockSearchLineCount, 1)).ToArray();
        public bool Enabled
        {
            get => Volatile.Read(ref _enabled) != 0;
            set => Volatile.Write(ref _enabled, value ? 1 : 0);
        }

        public int ClockSearchLinePeriod { get; } = Math.Max(clockSearchLineCount, 1);

        public bool GetLineDecodingEnabled(int fieldLine)
        {
            int lineWithinField = fieldLine % Math.Max(ClockSearchLinePeriod, 1);
            return lineWithinField < _lineDecodingEnabled.Length
                && Volatile.Read(ref _lineDecodingEnabled[lineWithinField]) != 0;
        }

        public void SetLineDecodingEnabled(int lineWithinField, bool enabled)
        {
            if ((uint)lineWithinField < (uint)_lineDecodingEnabled.Length)
                Volatile.Write(
                    ref _lineDecodingEnabled[lineWithinField], enabled ? 1 : 0);
        }

        public int GetClockSearchOffset(int fieldLine)
        {
            int lineWithinField = fieldLine % Math.Max(ClockSearchLinePeriod, 1);
            return lineWithinField < _clockSearchOffsets.Length
                ? Volatile.Read(ref _clockSearchOffsets[lineWithinField])
                : 0;
        }

        public void SetClockSearchOffset(int lineWithinField, int samples)
        {
            if ((uint)lineWithinField < (uint)_clockSearchOffsets.Length)
                Volatile.Write(ref _clockSearchOffsets[lineWithinField], samples);
        }

        public double GetManualPacketSpanSamples(int fieldLine)
        {
            int lineWithinField = fieldLine % Math.Max(ClockSearchLinePeriod, 1);
            return lineWithinField < _manualPacketSpanSamples.Length
                ? Volatile.Read(ref _manualPacketSpanSamples[lineWithinField])
                : -1;
        }

        public void SetManualPacketSpanSamples(int lineWithinField, double samples)
        {
            if ((uint)lineWithinField < (uint)_manualPacketSpanSamples.Length)
                Volatile.Write(ref _manualPacketSpanSamples[lineWithinField], samples);
        }
    }

    // Values are stored in the session state, so existing ones must not change.
    private enum LiveRawVbiStorage
    {
        None = 0,
        TemporaryFile = 1,
        SpecificLocation = 2,
    }

    private sealed record LiveRawVbiStorageItem(LiveRawVbiStorage Storage, string Name)
    {
        public override string ToString() => Name;
    }

    private enum LiveCaptureCompletionChoice
    {
        Discard,
        OpenDecoded,
    }

    private sealed class RecordingReadStream(Stream source, params Stream[] recordings) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count > 0)
                foreach (Stream recording in recordings)
                    await recording.WriteAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = source.Read(buffer, offset, count);
            if (read > 0)
                foreach (Stream recording in recordings)
                    recording.Write(buffer, offset, read);
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static readonly CaptureCardPreset[] BuiltInCaptureCardPresets =
    {
        new() { Name = "SAA7131 PCI", Chipset = "SAA7131", Interface = "PCI", SampleRate = 27000000, LineLength = 2048, LineStart = 0, LineStartEnd = 60, SampleType = "UInt8", FieldLines = 17, FieldRangeStart = 0, FieldRangeEnd = 16, IsBuiltIn = true },
        new() { Name = "SAA7131 USB", Chipset = "SAA7131", Interface = "USB", SampleRate = 27000000, LineLength = 1440, LineStart = 0, LineStartEnd = 60, SampleType = "UInt8", FieldLines = 16, FieldRangeStart = 0, FieldRangeEnd = 16, IsBuiltIn = true },
        new() { Name = "SAA7135 PCI", Chipset = "SAA7135", Interface = "PCI / DirectShow", SampleRate = 27000000, LineLength = 1600, LineStart = 0, LineStartEnd = 60, SampleType = "UInt8", FieldLines = 18, FieldRangeStart = 0, FieldRangeEnd = 18, IsBuiltIn = true },
        new() { Name = "August VGB100 USB", Chipset = "August VGB100", Interface = "USB", SampleRate = 27000000, LineLength = 1440, LineStart = 0, LineStartEnd = 60, SampleType = "UInt8", FieldLines = 16, FieldRangeStart = 0, FieldRangeEnd = 16, IsBuiltIn = true },
        new() { Name = "Elgato Video Capture (0FD9:0033)", Chipset = "Empia EM2860 + SAA711x", Interface = "USB", SampleRate = 13500000, LineLength = 720, LineStart = 0, LineStartEnd = 60, SampleType = "UInt8", FieldLines = 18, FieldRangeStart = 0, FieldRangeEnd = 18, IsBuiltIn = true },
        new() { Name = "Elgato Video Capture V2 (0FD9:0037)", Chipset = "Conexant CX231xx", Interface = "USB", SampleRate = 27000000, LineLength = 1440, LineStart = 0, LineStartEnd = 60, SampleType = "UInt8", FieldLines = 18, FieldRangeStart = 0, FieldRangeEnd = 18, IsBuiltIn = true },
        new() { Name = "BT8x8 PCI", Chipset = "BT8x8", Interface = "PCI", SampleRate = 35468950, LineLength = 2048, LineStart = 60, LineStartEnd = 130, SampleType = "UInt8", FieldLines = 16, FieldRangeStart = 0, FieldRangeEnd = 16, IsBuiltIn = true },
        new() { Name = "CX88 PCI", Chipset = "CX88", Interface = "PCI", SampleRate = 35468950, LineLength = 2048, LineStart = 90, LineStartEnd = 150, SampleType = "UInt8", FieldLines = 18, FieldRangeStart = 1, FieldRangeEnd = 17, IsBuiltIn = true },
        new() { Name = "Hauppauge WinTV HVR-1200 PCIe", Chipset = "CX23885", Interface = "PCIe", SampleRate = 27000000, LineLength = 2048, LineStart = 0, LineStartEnd = 60, SampleType = "UInt8", FieldLines = 19, FieldRangeStart = 0, FieldRangeEnd = 19, IsBuiltIn = true },
        new() { Name = "VHS-decode Full TBC", Chipset = "VHS-decode", Interface = "TBC file", SampleRate = 17730000, LineLength = 1135, LineStart = 160, LineStartEnd = 190, SampleType = "UInt16", FieldLines = 313, FieldRangeStart = 6, FieldRangeEnd = 22, IsBuiltIn = true },
        new() { Name = "VHS-decode VBI-only TBC", Chipset = "VHS-decode", Interface = "TBC-VBI file", SampleRate = 17730000, LineLength = 1135, LineStart = 160, LineStartEnd = 190, SampleType = "UInt16", FieldLines = 16, FieldRangeStart = 0, FieldRangeEnd = 16, IsBuiltIn = true },
    };

    private sealed class RecentFileEntry
    {
        public string Path { get; set; } = string.Empty;
        public bool BroadcastPane { get; set; }
        public int? Magazine { get; set; }
        public int? Page { get; set; }
        public int? Subpage { get; set; }
        public int? Version { get; set; }
        public List<VideoBookmarkEntry> VideoBookmarks { get; set; } = new();
        public bool PageBookmarksInitialized { get; set; }
    }

    private sealed class VideoBookmarkEntry
    {
        public int Magazine { get; set; }
        public int Page { get; set; }
        public int Subpage { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed record PageBookmarkListEntry(VideoBookmarkEntry Bookmark, string Text)
    {
        public override string ToString() => Text;
    }

    private sealed record FontChoice(string Name, FontFamily Family)
    {
        public override string ToString() => Name;
    }

    private sealed record FontWeightChoice(string Name, FontWeight Weight)
    {
        public override string ToString() => Name;
    }

    private static readonly FontWeightChoice[] GridFontWeightChoices =
    {
        new("Light", FontWeight.Light),
        new("Normal", FontWeight.Normal),
        new("Medium", FontWeight.Medium),
        new("SemiBold", FontWeight.SemiBold),
        new("Bold", FontWeight.Bold),
    };
    private static readonly int[] GridFontSizePercentages = { 80, 85, 90, 95, 100, 105, 110, 115, 120 };
    private static readonly double[] GridFontThicknessChoices = { 0.0, 0.5, 1.0, 1.5 };

    private sealed record VideoEncoderChoice(string Name, string Description)
    {
        public override string ToString() => string.IsNullOrWhiteSpace(Description)
            ? Name
            : $"{Name} — {Description}";
    }

    private sealed class RuntimeFontCollection(Uri key) : FontCollectionBase
    {
        public override Uri Key { get; } = key;
    }

    private readonly string _sessionStatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TeletextRecoveReese",
        "session.json");

    private SessionState _sessionState = new();
    private static readonly Uri MacInstalledFontCollectionKey = new("fonts:MacInstalled");
    private static readonly string[] PreferredGridFontNames =
        { "TIFAX", "TeleText", "Menlo", "DejaVu Sans Mono", "Consolas" };
    private readonly List<FontChoice> _installedFontFamilies = new();
    private readonly RuntimeFontCollection _macInstalledFontCollection = new(MacInstalledFontCollectionKey);
    private readonly HashSet<string> _loadedMacFontFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FontFamily> _loadedMacFontFamilies =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _activeGridFontFamily;
    private NativeMenuItem? _nativeUndoMenuItem;
    private NativeMenuItem? _nativeRedoMenuItem;
    private NativeMenuItem? _nativeX26EnhancementsMenuItem;
    private NativeMenuItem? _nativeVideoBookmarksMenuItem;
    private NativeMenuItem? _nativeSuppressFlashMenuItem;
    private NativeMenuItem? _nativeRevealConcealedMenuItem;
    private NativeMenuItem? _nativeFastextCrcToolbarMenuItem;
    private NativeMenuItem? _nativeToolbarOnBottomMenuItem;
    private NativeMenuItem? _nativeExportVideoMenuItem;
    private NativeMenuItem? _nativeOpenRecentMenuItem;
    private NativeMenuItem? _nativeG0SubsetMenuItem;
    private NativeMenuItem? _nativeSecondaryG0SubsetMenuItem;
    private NativeMenuItem? _nativeCreateSquashedStreamMenuItem;
    private NativeMenuItem? _nativeApplySquashedRepairsMenuItem;
    private NativeMenuItem? _nativePreviousPageMenuItem;
    private NativeMenuItem? _nativeNextPageMenuItem;
    private NativeMenuItem? _nativeSwapSubpagesMenuItem;
    private NativeMenuItem? _nativeManageSquashedPagesMenuItem;
    private NativeMenuItem? _nativeSelectBroadcastSampleRangeMenuItem;
    private NativeMenuItem? _nativeBroadcastServiceDataMenuItem;
    private NativeMenuItem? _nativeOpenLiveVbiCaptureMenuItem;
    private NativeMenuItem? _nativeSaveCapturedStreamMenuItem;
    private NativeMenuItem? _nativeSaveMenuItem;
    private NativeMenuItem? _nativeSaveAsMenuItem;
    private NativeMenuItem? _nativeBatchExportScreenshotsMenuItem;
    private NativeMenuItem? _nativeCloseSquashedPageMenuItem;
    private NativeMenuItem? _nativeCloseFullBroadcastMenuItem;
    private NativeMenuItem? _nativeDisableLiveVbiVideoPreviewMenuItem;
    private NativeMenuItem? _nativeLinkPaneNavigationMenuItem;
    private NativeMenuItem? _nativeLinkDoubleHeightCellsMenuItem;
    private string? _ffmpegPath;
    private bool _ffmpegFoundAutomatically;
    private bool _showX26EnhancementsSidebar = true;
    private bool _showVideoBookmarks = true;
    private bool _updatingVideoBookmarkText;
    private bool _updatingPageBookmarkList;
    private bool _pageBookmarkNavigationPending;
    private bool _previewingBroadcastVersion;
    private int? _fileG0Subset;
    private int? _fileSecondaryG0Subset;
    private int _pinnedTransferRowHighlight = -1;
    private bool _suppressNextTransferRowClick;
    private int _blockBrowseVersionIndex = -1;
    private (int magazine, int page, int subpage)? _blockBrowseAddress;
    private int _blockBrowseColumn = -1;
    private int _blockBrowseRow = -1;
    private int _blockBrowseWidth;
    private int _blockBrowseHeight;
    private bool _blockBrowseHasPendingEdit;
    private readonly DispatcherTimer _flashTimer;
    private readonly DispatcherTimer _flashRollTimer;
    private bool _flashPhaseVisible = true;
    private bool _flashRollActive;
    private int _flashRollStartVersion;
    private int _flashRollOffset;
    private (int magazine, int page, int subpage)? _flashRollAddress;
    private int _fitWindowRequest;
    private bool _updatingFastextUi;
    private readonly TextBox[] _squashFastextPageFields = new TextBox[6];
    private readonly TextBox[] _squashFastextSubpageFields = new TextBox[6];
    private readonly TextBox[] _broadcastFastextPageFields = new TextBox[6];
    private readonly TextBox[] _broadcastFastextSubpageFields = new TextBox[6];
    private bool _reeseEasterEggTriggered;
    private bool _linkingPaneNavigation;
    private DateOnly? _lastLiveCaptureDate;
    private int _lastAddedCombinedPage = 0x100;
    private int _lastAddedSubpage;
    private readonly Dictionary<int, int> _lastCopySubpages = new();

    private static readonly DataFormat<byte[]> TeletextClipboardFormat =
        DataFormat.CreateBytesApplicationFormat("com.teletextrecovereese.raw-byte-block.v2");
    private static readonly uint[] Crc32Table = Enumerable.Range(0, 256).Select(index =>
    {
        uint value = (uint)index;
        for (int bit = 0; bit < 8; bit++)
            value = (value >> 1) ^ ((value & 1) == 0 ? 0u : 0xEDB88320u);
        return value;
    }).ToArray();

    public MainWindow() : this(false, false)
    {
    }

    public MainWindow(bool loadLastSession, bool startNewSession = false)
    {
        _loadLastSession = loadLastSession;
        _startNewSession = startNewSession;
        InitializeComponent();
        Title = AppVersion.DisplayName;
        if (OperatingSystem.IsMacOS())
        {
            WindowMenu.IsVisible = false;
        }
        else
        {
            WindowMenu.IsVisible = true;
            ClearValue(NativeMenu.MenuProperty);
        }
        InitializeNativeMenuReferences();
        // macOS has no kernel capture transport; the usermode VGB100 driver covers it.
        bool liveVbiCaptureAvailable = true;
        OpenLiveVbiCaptureMenuItem.IsEnabled = liveVbiCaptureAvailable;
        if (_nativeOpenLiveVbiCaptureMenuItem is not null)
            _nativeOpenLiveVbiCaptureMenuItem.IsEnabled = liveVbiCaptureAvailable;
        LoadSessionState();
        RefreshFfmpegPath();
        ExportVideoMenuItem.IsEnabled = true;
        if (_nativeExportVideoMenuItem is not null)
            _nativeExportVideoMenuItem.IsEnabled = true;
        ApplyThemePreference(_sessionState.Theme ?? "Dark");
        ApplyUiScalePreference(_sessionState.UiScalePercent ?? 100, resizeWindow: false);
        _showVideoBookmarks = _sessionState.ShowVideoBookmarks ?? true;
        RebuildOpenRecentMenus();
        ApplyToggleSessionState();
        _flashTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _flashTimer.Tick += (_, _) =>
        {
            _flashPhaseVisible = !_flashPhaseVisible;
            SquashGrid.FlashPhaseVisible = _flashPhaseVisible;
            BroadcastGrid.FlashPhaseVisible = _flashPhaseVisible;
        };
        _flashTimer.Start();
        _flashRollTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(50),
            DispatcherPriority.Render,
            OnFlashRollTick);
        SetX26EnhancementsSidebarVisibility(
            _sessionState.ShowX26EnhancementsSidebar ?? true,
            resizeWindow: false);
        InitializeTransferButtons();
        InitializeFastextToolbars();
        SquashGrid.IsActive = true;
        BroadcastGrid.IsActive = false;
        BroadcastGrid.ClearSelection();

        // The editor always starts with a real, saveable blank 100/0000 page.
        // Only the broadcast pane and row-transfer controls stay hidden until a
        // full capture is opened (or restored with -loadlast).
        if (BroadcastPaneGrid != null) BroadcastPaneGrid.IsVisible = false;
        if (TransferPaneGrid != null) TransferPaneGrid.IsVisible = false;
        ApplyX26EnhancementsSidebarVisibility(resizeWindow: false);
        ApplyVideoBookmarkSidebarVisibility(resizeWindow: false);
        SquashGrid.CellSelected += OnSquashGridCellSelected;
        SquashGrid.CloneDragEnabled = true;
        SquashGrid.CloneBlockDropRequested += OnCloneBlockDropRequested;
        SquashGrid.DiacriticMoveRequested += OnDiacriticMoveRequested;
        SquashGrid.DiacriticDeleteRequested += OnDiacriticDeleteRequested;
        SquashGrid.EnhancementHoverChanged += OnEnhancementHoverChanged;
        BroadcastGrid.CellSelected += OnBroadcastGridCellSelected;
        // Toolbar clicks and keyboard focus select a pane too; otherwise Page
        // menu actions can still target the opposite pane until a cell is clicked.
        SquashPaneGrid.AddHandler(PointerPressedEvent,
            (_, _) => OnSquashGridCellSelected(SquashGrid, EventArgs.Empty), RoutingStrategies.Tunnel);
        SquashPaneGrid.GotFocus += (_, _) => OnSquashGridCellSelected(SquashGrid, EventArgs.Empty);
        if (BroadcastPaneGrid is { } broadcastPane)
        {
            broadcastPane.AddHandler(PointerPressedEvent,
                (_, _) => OnBroadcastGridCellSelected(BroadcastGrid, EventArgs.Empty), RoutingStrategies.Tunnel);
            broadcastPane.GotFocus += (_, _) => OnBroadcastGridCellSelected(BroadcastGrid, EventArgs.Empty);
        }
        InitializeBlankSquashDocument();
        PrepareLoadLastSessionLayout();
        // Handle keyboard navigation in the tunnel phase, before the menu can
        // consume the cursor keys for its own focus navigation.
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel);
        Opened += OnWindowOpened;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _flashTimer.Stop();
            foreach (Bitmap bitmap in _toolbarIconBitmaps.Values)
                bitmap.Dispose();
            _toolbarIconBitmaps.Clear();
        };
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        Opened -= OnWindowOpened;
        InitializeStartupFontChoices(_sessionState.GridFontFamily);
        ApplyGridFont(_sessionState.GridFontFamily, persist: false);
        bool restorePreviousSession = !_startNewSession && _loadLastSession;
        if (!_startNewSession && !_loadLastSession && HasRestorableSession())
        {
            restorePreviousSession = await ConfirmRestorePreviousSessionAsync();
            if (!restorePreviousSession)
                DiscardRestorableSessionState();
        }

        if (restorePreviousSession)
        {
            await RestoreSessionFilesAsync();
            await SettleRestoredWorkspaceLayoutAsync();
        }
    }

    private bool HasRestorableSession() =>
        (!string.IsNullOrWhiteSpace(_sessionState.SquashFilePath)
         && File.Exists(_sessionState.SquashFilePath))
        || (!string.IsNullOrWhiteSpace(_sessionState.BroadcastFilePath)
            && File.Exists(_sessionState.BroadcastFilePath));

    private void DiscardRestorableSessionState()
    {
        _sessionState.SquashFilePath = null;
        _sessionState.SquashMagazine = null;
        _sessionState.SquashPage = null;
        _sessionState.SquashSubpage = null;
        _sessionState.BroadcastFilePath = null;
        _sessionState.BroadcastMagazine = null;
        _sessionState.BroadcastPage = null;
        _sessionState.BroadcastSubpage = null;
        _sessionState.BroadcastVersion = null;
        _sessionState.BroadcastRangeStartPacket = null;
        _sessionState.BroadcastRangeEndPacketExclusive = null;
        _sessionState.BroadcastRangeEndSampleHeaderPacket = null;
        SaveSessionState();
    }

    private async Task<bool> ConfirmRestorePreviousSessionAsync()
    {
        bool restore = false;
        var startNewButton = new Button
        {
            Content = "Start new session",
            MinWidth = 150,
            IsCancel = true,
        };
        var restoreButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(14),
        };
        var sessionDetails = new StackPanel { Spacing = 14 };
        var previewBitmaps = new List<Bitmap>();
        void AddSessionFile(string label, string? path, int? magazine, int? page, int? subpage,
            int? version = null, bool broadcast = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            string position = magazine is >= 1 and <= 8 && page is >= 0 and <= 255
                ? $"Page {magazine}{page:X2}"
                : "Page position unavailable";
            if (subpage is not null) position += $" · subpage {subpage:X4}";
            if (version is not null) position += $" · version v{version}";
            var filename = new TextBlock
            {
                Text = Path.GetFileName(path),
                TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            };
            ToolTip.SetTip(filename, path);
            var details = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    new TextBlock { Text = label, FontWeight = FontWeight.SemiBold },
                    filename,
                    new TextBlock { Text = position, Foreground = Brushes.LightGray,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap },
                },
            };
            Bitmap? preview = LoadSessionPagePreview(broadcast, path, magazine, page, subpage, version);
            if (preview is null)
                sessionDetails.Children.Add(details);
            else
            {
                previewBitmaps.Add(preview);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*"), ColumnSpacing = 12 };
                row.Children.Add(new Image
                {
                    Source = preview, Width = 144, Height = 135,
                    Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Top,
                });
                Grid.SetColumn(details, 1);
                row.Children.Add(details);
                sessionDetails.Children.Add(row);
            }
        }
        AddSessionFile("Squashed", _sessionState.SquashFilePath,
            _sessionState.SquashMagazine, _sessionState.SquashPage, _sessionState.SquashSubpage);
        AddSessionFile("Full broadcast", _sessionState.BroadcastFilePath,
            _sessionState.BroadcastMagazine, _sessionState.BroadcastPage, _sessionState.BroadcastSubpage,
            _sessionState.BroadcastVersion, broadcast: true);
        restoreButton.Content = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = "Previous session", FontWeight = FontWeight.SemiBold, FontSize = 16 },
                sessionDetails,
            },
        };
        ToolTip.SetTip(restoreButton, "Open previous session");
        var dialog = new Window
        {
            Title = "Previous session found",
            Width = 600,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Choose a session",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { startNewButton },
                    },
                    restoreButton,
                }
            }
        };
        restoreButton.Click += (_, _) =>
        {
            restore = true;
            dialog.Close();
        };
        startNewButton.Click += (_, _) => dialog.Close();
        try { await dialog.ShowDialog(this); }
        finally { foreach (Bitmap preview in previewBitmaps) preview.Dispose(); }
        return restore;
    }

    private async Task SettleRestoredWorkspaceLayoutAsync()
    {
        // On macOS, restoring both files can finish while Avalonia is still
        // measuring controls whose visibility changed during the load. A fit
        // requested in that interval may retain the transient (very large)
        // desired size until another visibility change forces a layout pass.
        // Reapply the final sidebar state and allow two render passes to settle
        // the complete dual-pane visual tree before doing the authoritative fit.
        ApplyX26EnhancementsSidebarVisibility(resizeWindow: false);
        ApplyVideoBookmarkSidebarVisibility(resizeWindow: false);

        if (Content is Control root)
        {
            root.InvalidateMeasure();
            root.InvalidateArrange();
        }
        MainGrid.InvalidateMeasure();
        MainGrid.InvalidateArrange();

        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);

        if (Content is Control settledRoot)
        {
            settledRoot.InvalidateMeasure();
            settledRoot.InvalidateArrange();
        }

        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        FitWindowToContent();

        // macOS centers the SizeToContent client rectangle before the native
        // titlebar has its final size. Keep its correct horizontal placement,
        // but correct the vertical coordinate using the complete native frame.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        CenterRestoredWindowFrameVertically();
    }

    private void CenterRestoredWindowFrameVertically()
    {
        if (!OperatingSystem.IsMacOS()) return;

        Screen? screen = Screens.ScreenFromWindow(this);
        Size frameSize = FrameSize ?? Bounds.Size;
        if (screen is null || frameSize.Height <= 0) return;

        PixelRect workArea = screen.WorkingArea;
        int frameHeight = PixelSize.FromSize(frameSize, RenderScaling).Height;
        int centeredY = workArea.Y + (workArea.Height - frameHeight) / 2;
        Position = new PixelPoint(Position.X, centeredY);
    }

    private void PrepareLoadLastSessionLayout()
    {
        if (_startNewSession
            || !_loadLastSession
            || string.IsNullOrWhiteSpace(_sessionState.SquashFilePath)
            || string.IsNullOrWhiteSpace(_sessionState.BroadcastFilePath)
            || !File.Exists(_sessionState.SquashFilePath)
            || !File.Exists(_sessionState.BroadcastFilePath))
            return;

        // Both panes have fixed geometry, so expose the final visual tree before
        // the native window is first shown. SizeToContent can then calculate the
        // dual-pane size up front and CenterScreen lets the OS place that final
        // window, rather than centering the small initial pane and growing it.
        _squashPaneEstablished = true;
        SquashPaneGrid.IsVisible = true;
        TransferPaneGrid.IsVisible = true;
        BroadcastPaneGrid.IsVisible = true;
        // The temporary blank document hides this row because it has only one
        // address. A restored squash normally reveals it after indexing, which
        // otherwise makes the already-centered window grow downward.
        SquashToolbar.IsVisible = true;
        ApplyX26EnhancementsSidebarVisibility(resizeWindow: false);
        ApplyVideoBookmarkSidebarVisibility(resizeWindow: false);
        FitWindowToContent();
    }

    private void InitializeStartupFontChoices(string? requestedFamilyName)
    {
        _installedFontFamilies.Clear();

        // Resolving every installed typeface is surprisingly expensive on Linux
        // systems with large Fontconfig catalogs. The complete list is only needed
        // by the font picker, so startup probes just the saved font, our preferred
        // fonts and Avalonia's default font.
        IEnumerable<string> candidates = new[] { requestedFamilyName }
            .Concat(PreferredGridFontNames)
            .Append(FontManager.Current.DefaultFontFamily.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (string name in candidates)
        {
            var family = new FontFamily(name);
            if (CanResolveSystemFont(family))
                _installedFontFamilies.Add(new FontChoice(name, family));
        }

        // Avalonia can report success here by silently resolving an unknown
        // family to the platform fallback. Fonts such as TIFAX installed in a
        // macOS Fonts directory must be registered with our runtime collection
        // before the saved family name is applied.
        if (OperatingSystem.IsMacOS() && !string.IsNullOrWhiteSpace(requestedFamilyName))
            LoadMacFontsMissingFromSystemCatalog(CancellationToken.None);

        if (_installedFontFamilies.Count == 0)
        {
            FontFamily family = FontManager.Current.DefaultFontFamily;
            _installedFontFamilies.Add(new FontChoice(family.Name, family));
        }
    }

    private void InitializeInstalledFonts(CancellationToken cancellationToken = default)
    {
        var installedFonts = new List<FontChoice>();
        var knownNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FontFamily family in FontManager.Current.SystemFonts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(family.Name) || !knownNames.Add(family.Name))
                continue;
            if (CanResolveSystemFont(family))
                installedFonts.Add(new FontChoice(family.Name, family));
        }

        _installedFontFamilies.Clear();
        _installedFontFamilies.AddRange(installedFonts);

        if (OperatingSystem.IsMacOS())
            LoadMacFontsMissingFromSystemCatalog(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        _installedFontFamilies.Sort((left, right) =>
            StringComparer.CurrentCultureIgnoreCase.Compare(left.Name, right.Name));
    }

    private static bool CanResolveSystemFont(FontFamily family)
    {
        try
        {
            return FontManager.Current.TryGetGlyphTypeface(new Typeface(family), out _);
        }
        catch
        {
            return false;
        }
    }

    private void LoadMacFontsMissingFromSystemCatalog(CancellationToken cancellationToken)
    {
        void UpsertFontChoice(string name, FontFamily family)
        {
            int existingIndex = _installedFontFamilies.FindIndex(choice =>
                string.Equals(choice.Name, name, StringComparison.OrdinalIgnoreCase));
            var choice = new FontChoice(name, family);
            if (existingIndex >= 0)
                _installedFontFamilies[existingIndex] = choice;
            else
                _installedFontFamilies.Add(choice);
        }

        foreach ((string name, FontFamily family) in _loadedMacFontFamilies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpsertFontChoice(name, family);
        }

        string userFonts = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library",
            "Fonts");

        bool addedTypeface = false;
        foreach (string directory in new[] { userFonts, "/Library/Fonts" })
        {
            if (!Directory.Exists(directory)) continue;

            IEnumerable<string> fontFiles;
            try
            {
                fontFiles = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).ToArray();
            }
            catch
            {
                continue;
            }

            foreach (string path in fontFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string extension = Path.GetExtension(path);
                if (!extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                    !extension.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                    !extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!_loadedMacFontFiles.Add(path)) continue;

                try
                {
                    using FileStream stream = File.OpenRead(path);
                    if (!_macInstalledFontCollection.TryAddGlyphTypeface(stream, out GlyphTypeface? glyphTypeface))
                        continue;

                    addedTypeface = true;
                    IEnumerable<string?> names = new[]
                        {
                            glyphTypeface.FamilyName,
                            glyphTypeface.TypographicFamilyName,
                        }
                        .Concat(glyphTypeface.FamilyNames.Values);

                    foreach (string name in names
                                 .Where(name => !string.IsNullOrWhiteSpace(name))
                                 .Select(name => name!)
                                 .Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var family = new FontFamily($"{MacInstalledFontCollectionKey}#{name}");
                        _loadedMacFontFamilies[name] = family;
                        UpsertFontChoice(name, family);
                    }
                }
                catch
                {
                    // A malformed or unsupported font must not prevent the picker from opening.
                }
            }
        }

        if (addedTypeface)
            FontManager.Current.AddFontCollection(_macInstalledFontCollection);
    }

    private async void OnChooseFontClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (!await LoadInstalledFontsWithProgressAsync())
                return;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not load fonts", ex.Message);
            return;
        }

        FontChoice? choice = await ShowFontPickerAsync();
        if (choice is null) return;

        ApplyGridFont(choice.Name, persist: true);
        try
        {
            await SaveSessionStateAsync();
        }
        catch { }
    }

    private async Task<bool> LoadInstalledFontsWithProgressAsync()
    {
        using var cancellation = new CancellationTokenSource();
        List<FontChoice> previousChoices = _installedFontFamilies.ToList();
        var progress = new ProgressBar
        {
            IsIndeterminate = true,
            Width = 300,
            Height = 8,
        };
        var abortButton = new Button
        {
            Content = "Abort",
            Width = 90,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var dialog = new Window
        {
            Title = "Loading fonts",
            Width = 380,
            Height = 190,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(24),
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Loading installed fonts…",
                        FontSize = 16,
                        FontWeight = FontWeight.SemiBold,
                    },
                    new TextBlock
                    {
                        Text = "This can take a moment on systems with many fonts.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    progress,
                    abortButton,
                },
            },
        };

        Exception? loadError = null;
        bool aborted = false;
        bool loading = true;
        abortButton.Click += (_, _) =>
        {
            abortButton.IsEnabled = false;
            abortButton.Content = "Aborting…";
            cancellation.Cancel();
        };
        dialog.Closing += (_, e) =>
        {
            if (loading)
                e.Cancel = true;
        };
        dialog.Opened += async (_, _) =>
        {
            // Let Avalonia render the dialog before starting the expensive scan.
            await Task.Yield();
            try
            {
                await Task.Run(
                    () => InitializeInstalledFonts(cancellation.Token),
                    cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                aborted = true;
                _installedFontFamilies.Clear();
                _installedFontFamilies.AddRange(previousChoices);
            }
            catch (Exception ex)
            {
                loadError = ex;
            }
            finally
            {
                loading = false;
                dialog.Close();
            }
        };

        await dialog.ShowDialog(this);
        if (loadError is not null)
            throw new InvalidOperationException(
                $"The installed font list could not be loaded: {loadError.Message}",
                loadError);
        return !aborted;
    }

    private async void OnCaptureCardPresetsClicked(object? sender, RoutedEventArgs e) =>
        await ShowCaptureCardPresetsAsync();

    private async void OnPreferencesClicked(object? sender, RoutedEventArgs e) =>
        await ShowPreferencesAsync();

    internal Task ShowPreferencesFromApplicationMenuAsync() => ShowPreferencesAsync();

    private async Task ShowPreferencesAsync()
    {
        string[] dateOrders = ["Day.Month.Year", "Month.Day.Year", "Year-Month-Day"];
        int currentOrder = Array.IndexOf(dateOrders, _sessionState.DateDisplayOrder ?? "Day.Month.Year");
        var dateOrder = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = dateOrders,
            SelectedIndex = Math.Max(currentOrder, 0),
        };
        string[] namingFormats =
        [
            "Compact (channel-date)",
            "Full (channel-date-start-end-CRC32)",
        ];
        var namingFormat = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = namingFormats,
            SelectedIndex = IsFullCaptureNamingFormat() ? 1 : 0,
        };
        var theme = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Dark", "Light", "Automatic (system)" },
            SelectedIndex = string.Equals(_sessionState.Theme, "Light", StringComparison.Ordinal) ? 1
                : string.Equals(_sessionState.Theme, "Automatic", StringComparison.Ordinal) ? 2
                : 0,
        };
        int[] uiScalePercentages = [75, 100, 125, 150, 175, 200];
        int savedUiScale = NormalizeUiScalePercent(_sessionState.UiScalePercent ?? 100);
        var uiScale = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = uiScalePercentages.Select(value => $"{value}%").ToArray(),
            SelectedIndex = Array.IndexOf(uiScalePercentages, savedUiScale),
        };
        var themeLabel = new TextBlock
        {
            Text = "Application theme",
            FontWeight = FontWeight.SemiBold,
        };
        var uiScaleLabel = new TextBlock
        {
            Text = "UI scaling",
            FontWeight = FontWeight.SemiBold,
        };
        var appearanceGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 20,
            RowSpacing = 6,
        };
        Grid.SetRow(theme, 1);
        Grid.SetColumn(uiScaleLabel, 1);
        Grid.SetRow(uiScale, 1);
        Grid.SetColumn(uiScale, 1);
        appearanceGrid.Children.Add(themeLabel);
        appearanceGrid.Children.Add(theme);
        appearanceGrid.Children.Add(uiScaleLabel);
        appearanceGrid.Children.Add(uiScale);
        var preview = new TextBlock
        {
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.LightGray,
        };
        void UpdatePreview()
        {
            string order = dateOrder.SelectedItem as string ?? dateOrders[0];
            string date = FormatDate(new DateOnly(2026, 9, 8), order);
            preview.Text = namingFormat.SelectedIndex == 1
                ? $"Preview: CEEFAX-{date}-1803-2014-AB12CD34.t42"
                : $"Preview: CEEFAX-{date}.t42";
        }
        dateOrder.SelectionChanged += (_, _) => UpdatePreview();
        namingFormat.SelectionChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        var ffmpegPathTextBox = new TextBox
        {
            Width = 410,
            Text = _ffmpegFoundAutomatically
                ? _ffmpegPath
                : _sessionState.FfmpegPath ?? string.Empty,
            IsReadOnly = _ffmpegFoundAutomatically,
            PlaceholderText = OperatingSystem.IsWindows() ? "Path to ffmpeg.exe" : "Path to ffmpeg",
        };
        var selectFfmpegButton = new Button
        {
            Content = "Select…",
            Width = 90,
            IsEnabled = !_ffmpegFoundAutomatically,
        };
        var ffmpegStatus = new TextBlock
        {
            Text = _ffmpegFoundAutomatically
                ? "FFmpeg was found in PATH."
                : _ffmpegPath is not null
                    ? "FFmpeg was found at the configured location."
                    : "FFmpeg was not detected. Select its executable if it is installed.",
            Foreground = Brushes.LightGray,
            TextWrapping = TextWrapping.Wrap,
        };

        var cancelButton = new Button { Content = "Cancel", Width = 90 };
        var saveButton = new Button { Content = "Save", Width = 90, IsDefault = true };
        var dialog = new Window
        {
            Title = "Preferences",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 10,
                Children =
                {
                    appearanceGrid,
                    new TextBlock { Text = "Date display", FontWeight = FontWeight.SemiBold },
                    dateOrder,
                    new TextBlock { Text = "Capture file naming", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                    namingFormat,
                    preview,
                    new TextBlock { Text = "FFmpeg path", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 6, 0, 0) },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children = { ffmpegPathTextBox, selectFfmpegButton },
                    },
                    ffmpegStatus,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Margin = new Thickness(0, 10, 0, 0),
                        Children = { cancelButton, saveButton },
                    },
                },
            },
        };
        selectFfmpegButton.Click += async (_, _) =>
        {
            var files = await OpenFilePickerRememberingFolderAsync(dialog.StorageProvider, new FilePickerOpenOptions
            {
                Title = "Select FFmpeg executable",
                AllowMultiple = false,
                FileTypeFilter = new[] { FilePickerFileTypes.All },
            });
            if (files.Count == 0) return;
            ffmpegPathTextBox.Text = files[0].Path.IsFile
                ? files[0].Path.LocalPath
                : files[0].Path.ToString();
            ffmpegStatus.Text = "The selected FFmpeg location will be used after saving preferences.";
        };
        cancelButton.Click += (_, _) => dialog.Close();
        saveButton.Click += (_, _) =>
        {
            _sessionState.DateDisplayOrder = dateOrder.SelectedItem as string ?? dateOrders[0];
            _sessionState.CaptureNamingFormat = namingFormat.SelectedIndex == 1
                ? "Full"
                : "Compact";
            _sessionState.Theme = theme.SelectedIndex switch
            {
                1 => "Light",
                2 => "Automatic",
                _ => "Dark",
            };
            _sessionState.UiScalePercent = uiScalePercentages[Math.Max(uiScale.SelectedIndex, 0)];
            if (!_ffmpegFoundAutomatically)
                _sessionState.FfmpegPath = string.IsNullOrWhiteSpace(ffmpegPathTextBox.Text)
                    ? null
                    : ffmpegPathTextBox.Text.Trim();
            RefreshFfmpegPath();
            ApplyThemePreference(_sessionState.Theme);
            ApplyUiScalePreference(_sessionState.UiScalePercent.Value, resizeWindow: true);
            SaveSessionState();

            if (_broadcastPackets.Count > 0)
                _broadcastStreamIdentity = AnalyzeTeletextStreamIdentity(_broadcastPackets);
            if (_squashPackets.Count > 0)
                _squashStreamIdentity = AnalyzeTeletextStreamIdentity(_squashPackets);
            if (_lastLiveCaptureDate is { } liveDate)
                SetLiveCaptureDate(liveDate);
            UpdateWindowAndPaneTitles();
            dialog.Close();
        };
        await dialog.ShowDialog(this);
    }

    private string FormatConfiguredDate(DateOnly date) => FormatDate(
        date,
        _sessionState.DateDisplayOrder ?? "Day.Month.Year");

    private static string FormatDate(DateOnly date, string order)
    {
        string pattern = order switch
        {
            "Month.Day.Year" => "MM.dd.yyyy",
            "Year-Month-Day" => "yyyy-MM-dd",
            _ => "dd.MM.yyyy",
        };
        return date.ToString(pattern, CultureInfo.InvariantCulture);
    }

    private bool IsFullCaptureNamingFormat() =>
        string.Equals(_sessionState.CaptureNamingFormat, "Full", StringComparison.Ordinal)
        // Retain the user's existing selection from the previous wording.
        || string.Equals(_sessionState.CaptureNamingFormat, "ArchivalCompact", StringComparison.Ordinal);

    private static void ApplyThemePreference(string theme)
    {
        if (Application.Current is not { } application) return;
        application.RequestedThemeVariant = theme switch
        {
            "Light" => ThemeVariant.Light,
            "Automatic" => ThemeVariant.Default,
            _ => ThemeVariant.Dark,
        };
    }

    private static int NormalizeUiScalePercent(int value)
    {
        int clamped = Math.Clamp(value, 75, 200);
        return 100 + (int)Math.Round((clamped - 100) / 25.0) * 25;
    }

    private void ApplyUiScalePreference(int percent, bool resizeWindow)
    {
        int normalized = NormalizeUiScalePercent(percent);
        double scale = normalized / 100.0;
        App.UiScalePercent = normalized;
        UiScaleLayout.LayoutTransform = new ScaleTransform(scale, scale);
        _sessionState.UiScalePercent = normalized;
        UiScaleLayout.InvalidateMeasure();
        if (resizeWindow)
            FitWindowToContent();
    }

    private async Task ShowCaptureCardPresetsAsync()
    {
        _sessionState.CustomCaptureCardPresets ??= new List<CaptureCardPreset>();
        var presetList = new ListBox { Width = 270 };
        ScrollViewer.SetVerticalScrollBarVisibility(
            presetList, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        var details = new TextBlock
        {
            Width = 390,
            MinHeight = 250,
            FontFamily = new FontFamily("Menlo,DejaVu Sans Mono,monospace"),
            TextWrapping = TextWrapping.Wrap,
        };
        var newButton = new Button { Content = "New…", Width = 90 };
        var cloneEditButton = new Button { Content = "Clone…", Width = 90, IsEnabled = false };
        var deleteButton = new Button
        {
            Content = "Delete",
            Width = 90,
            IsEnabled = false,
            Background = new SolidColorBrush(Color.Parse("#B42318")),
            Foreground = Brushes.White,
        };
        var closeButton = new Button { Content = "Close", Width = 90, IsCancel = true };

        List<CaptureCardPreset> GetPresets() => BuiltInCaptureCardPresets
            .Concat(_sessionState.CustomCaptureCardPresets)
            .ToList();

        void RefreshPresets(CaptureCardPreset? select = null)
        {
            List<CaptureCardPreset> presets = GetPresets();
            presetList.ItemsSource = presets;
            presetList.SelectedItem = select ?? presets.FirstOrDefault();
            if (presetList.SelectedItem is { } selected)
                presetList.ScrollIntoView(selected);
        }

        void ShowDetails(CaptureCardPreset? preset)
        {
            if (preset is null)
            {
                details.Text = "Select a preset to see its capture parameters.";
                deleteButton.IsEnabled = false;
                cloneEditButton.IsEnabled = false;
                return;
            }

            details.Text =
                $"Name              {preset.Name}\n" +
                $"Chipset / family  {preset.Chipset}\n" +
                $"Interface         {preset.Interface}\n\n" +
                $"Sample rate       {preset.SampleRate:N0} Hz\n" +
                $"Line length       {preset.LineLength} samples\n" +
                $"Line start range  {preset.LineStart}–{preset.LineStartEnd} (end exclusive)\n" +
                $"Sample type       {preset.SampleType}\n" +
                $"Field lines       {preset.FieldLines}\n" +
                $"Field range       {preset.FieldRangeStart}–{preset.FieldRangeEnd} (end exclusive)\n" +
                $"Std-dev threshold {preset.StandardDeviationThreshold:0.##}\n" +
                $"Signal threshold  {preset.SignalLevelThreshold:0.##}\n" +
                $"CRI/FC range      {preset.CriFcRangeThreshold:0.##}\n" +
                $"CRI/FC confidence {preset.CriFcConfidenceThreshold:0.##}\n\n" +
                (preset.IsBuiltIn ? "Built-in preset" : "User preset");
            deleteButton.IsEnabled = !preset.IsBuiltIn;
            cloneEditButton.IsEnabled = true;
            cloneEditButton.Content = preset.IsBuiltIn ? "Clone…" : "Edit…";
        }

        var dialog = new Window
        {
            Title = "Capture card presets",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var columns = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto"),
            ColumnSpacing = 18,
            Children = { presetList, details },
        };
        Grid.SetColumn(details, 1);
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,* ,Auto") };
        var editButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { newButton, cloneEditButton, deleteButton },
        };
        buttons.Children.Add(editButtons);
        Grid.SetColumn(closeButton, 2);
        buttons.Children.Add(closeButton);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = "VBI capture card configurations",
                    FontSize = 16,
                    FontWeight = FontWeight.SemiBold,
                },
                columns,
                buttons,
            },
        };

        presetList.SelectionChanged += (_, _) =>
            ShowDetails(presetList.SelectedItem as CaptureCardPreset);
        newButton.Click += async (_, _) =>
        {
            CaptureCardPreset? preset = await ShowNewCaptureCardPresetAsync(dialog, GetPresets());
            if (preset is null) return;
            _sessionState.CustomCaptureCardPresets.Add(preset);
            SaveSessionState();
            RefreshPresets(preset);
        };
        cloneEditButton.Click += async (_, _) =>
        {
            if (presetList.SelectedItem is not CaptureCardPreset selected) return;
            bool editing = !selected.IsBuiltIn;
            List<CaptureCardPreset> presets = GetPresets();
            string suggestedName = selected.Name;
            if (!editing)
            {
                suggestedName = $"{selected.Name} (copy)";
                int copyNumber = 2;
                while (presets.Any(p => string.Equals(p.Name, suggestedName, StringComparison.OrdinalIgnoreCase)))
                    suggestedName = $"{selected.Name} (copy {copyNumber++})";
            }
            CaptureCardPreset? saved = await ShowNewCaptureCardPresetAsync(
                dialog, presets, selected, editing, suggestedName);
            if (saved is null) return;
            if (editing)
            {
                int index = _sessionState.CustomCaptureCardPresets.IndexOf(selected);
                if (index < 0) return;
                _sessionState.CustomCaptureCardPresets[index] = saved;
                if (string.Equals(_sessionState.LastCaptureCardPresetName, selected.Name, StringComparison.OrdinalIgnoreCase))
                    _sessionState.LastCaptureCardPresetName = saved.Name;
            }
            else
                _sessionState.CustomCaptureCardPresets.Add(saved);
            SaveSessionState();
            RefreshPresets(saved);
        };
        deleteButton.Click += (_, _) =>
        {
            if (presetList.SelectedItem is not CaptureCardPreset { IsBuiltIn: false } preset) return;
            _sessionState.CustomCaptureCardPresets.Remove(preset);
            SaveSessionState();
            RefreshPresets();
        };
        closeButton.Click += (_, _) => dialog.Close();

        // Measure the built-in list with the actual theme and font before adding
        // custom entries. Keep that viewport height for the rest of this dialog.
        presetList.ItemsSource = BuiltInCaptureCardPresets;
        presetList.SelectedItem = BuiltInCaptureCardPresets.FirstOrDefault();
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            presetList.Height = Math.Ceiling(presetList.Bounds.Height);
            RefreshPresets();
        }, DispatcherPriority.Loaded);
        await dialog.ShowDialog(this);
    }

    private static async Task<CaptureCardPreset?> ShowNewCaptureCardPresetAsync(
        Window owner,
        IReadOnlyCollection<CaptureCardPreset> existingPresets,
        CaptureCardPreset? initial = null,
        bool editing = false,
        string? suggestedName = null)
    {
        var name = new TextBox
        {
            Width = 250,
            PlaceholderText = "Card manufacturer and model",
            Text = suggestedName ?? initial?.Name ?? string.Empty,
        };
        var chipset = new TextBox
        {
            Width = 250,
            PlaceholderText = "e.g. SAA7131",
            Text = initial?.Chipset ?? string.Empty,
        };
        string[] interfaceChoices = ["PCI", "PCIe", "USB", "DirectShow", "V4L2", "TBC file", "Other"];
        if (initial is not null && !string.IsNullOrWhiteSpace(initial.Interface)
            && !interfaceChoices.Contains(initial.Interface))
            interfaceChoices = [.. interfaceChoices, initial.Interface];
        var cardInterface = new ComboBox
        {
            Width = 250,
            ItemsSource = interfaceChoices,
            SelectedItem = interfaceChoices.Contains(initial?.Interface ?? string.Empty)
                ? initial!.Interface
                : interfaceChoices[0],
        };
        var sampleRate = new NumericUpDown { Width = 250, Minimum = 1, Maximum = 1000000000, Value = 27000000, Increment = 1000 };
        var lineLength = new NumericUpDown { Width = 250, Minimum = 1, Maximum = 100000, Value = 2048 };
        var lineStart = new NumericUpDown { Width = 115, Minimum = 0, Maximum = 100000, Value = 0 };
        var lineStartEnd = new NumericUpDown { Width = 115, Minimum = 1, Maximum = 100000, Value = 60 };
        var sampleType = new ComboBox { Width = 250, ItemsSource = new[] { "UInt8", "UInt16" }, SelectedIndex = 0 };
        var fieldLines = new NumericUpDown { Width = 250, Minimum = 1, Maximum = 10000, Value = 17 };
        var fieldRangeStart = new NumericUpDown { Width = 115, Minimum = 0, Maximum = 10000, Value = 0 };
        var fieldRangeEnd = new NumericUpDown { Width = 115, Minimum = 1, Maximum = 10000, Value = 16 };
        var stdDevThreshold = new NumericUpDown { Width = 250, Minimum = 0, Maximum = 255, Value = 14, Increment = 1 };
        var signalThreshold = new NumericUpDown { Width = 250, Minimum = 0, Maximum = 255, Value = 64, Increment = 1 };
        var criFcRangeThreshold = new NumericUpDown { Width = 250, Minimum = 0, Maximum = 255, Value = 28, Increment = 1 };
        var criFcConfidenceThreshold = new NumericUpDown
        {
            Width = 250, Minimum = 0, Maximum = 1, Value = 0.20m,
            Increment = 0.01m, FormatString = "0.00",
        };
        if (initial is not null)
        {
            sampleRate.Value = (decimal)initial.SampleRate;
            lineLength.Value = initial.LineLength;
            lineStart.Value = initial.LineStart;
            lineStartEnd.Value = initial.LineStartEnd;
            sampleType.SelectedItem = initial.SampleType;
            fieldLines.Value = initial.FieldLines;
            fieldRangeStart.Value = initial.FieldRangeStart;
            fieldRangeEnd.Value = initial.FieldRangeEnd;
            stdDevThreshold.Value = (decimal)initial.StandardDeviationThreshold;
            signalThreshold.Value = (decimal)initial.SignalLevelThreshold;
            criFcRangeThreshold.Value = (decimal)initial.CriFcRangeThreshold;
            criFcConfidenceThreshold.Value = (decimal)initial.CriFcConfidenceThreshold;
        }
        var error = new TextBlock { Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap };
        var saveButton = new Button { Content = "Save", Width = 90, IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", Width = 90, IsCancel = true };

        var form = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("190,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto,Auto"),
            RowSpacing = 9,
            ColumnSpacing = 12,
        };
        void AddField(int row, string label, Control control)
        {
            var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(text, row);
            form.Children.Add(text);
            Grid.SetRow(control, row);
            Grid.SetColumn(control, 1);
            form.Children.Add(control);
        }
        static StackPanel RangeControls(Control start, Control end) => new()
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { start, new TextBlock { Text = "to", VerticalAlignment = VerticalAlignment.Center }, end },
        };
        AddField(0, "Card preset name", name);
        AddField(1, "Chipset / family", chipset);
        AddField(2, "Interface", cardInterface);
        AddField(3, "Sample rate (Hz)", sampleRate);
        AddField(4, "Line length (samples)", lineLength);
        AddField(5, "Line start range", RangeControls(lineStart, lineStartEnd));
        AddField(6, "Sample type", sampleType);
        AddField(7, "Lines per field", fieldLines);
        AddField(8, "Field range", RangeControls(fieldRangeStart, fieldRangeEnd));
        AddField(9, "Std-dev threshold", stdDevThreshold);
        AddField(10, "Signal level threshold", signalThreshold);
        AddField(11, "CRI/FC range threshold", criFcRangeThreshold);
        AddField(12, "CRI/FC confidence", criFcConfidenceThreshold);

        var dialog = new Window
        {
            Title = editing ? "Edit capture card preset"
                : initial?.IsBuiltIn == true ? "Clone capture card preset" : "New capture card preset",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Width = 470,
                Spacing = 12,
                Children =
                {
                    form,
                    error,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, saveButton },
                    },
                },
            },
        };

        CaptureCardPreset? result = null;
        saveButton.Click += (_, _) =>
        {
            string presetName = name.Text?.Trim() ?? string.Empty;
            int start = (int)(lineStart.Value ?? 0);
            int startEnd = (int)(lineStartEnd.Value ?? 0);
            int rangeStart = (int)(fieldRangeStart.Value ?? 0);
            int rangeEnd = (int)(fieldRangeEnd.Value ?? 0);
            int lines = (int)(fieldLines.Value ?? 0);
            if (string.IsNullOrWhiteSpace(presetName))
                error.Text = "Enter a card preset name.";
            else if (existingPresets.Any(p => (!editing || !ReferenceEquals(p, initial))
                         && string.Equals(p.Name, presetName, StringComparison.OrdinalIgnoreCase)))
                error.Text = "A preset with this name already exists.";
            else if (startEnd <= start)
                error.Text = "Line start range end must be greater than its start.";
            else if (rangeEnd <= rangeStart || rangeEnd > lines)
                error.Text = "Field range must be non-empty and fit inside the number of field lines.";
            else
            {
                result = new CaptureCardPreset
                {
                    Name = presetName,
                    Chipset = chipset.Text?.Trim() ?? string.Empty,
                    Interface = cardInterface.SelectedItem?.ToString() ?? "Other",
                    SampleRate = (double)(sampleRate.Value ?? 27000000),
                    LineLength = (int)(lineLength.Value ?? 2048),
                    LineStart = start,
                    LineStartEnd = startEnd,
                    SampleType = sampleType.SelectedItem?.ToString() ?? "UInt8",
                    FieldLines = lines,
                    FieldRangeStart = rangeStart,
                    FieldRangeEnd = rangeEnd,
                    StandardDeviationThreshold = (float)(stdDevThreshold.Value ?? 14),
                    SignalLevelThreshold = (float)(signalThreshold.Value ?? 64),
                    CriFcRangeThreshold = (float)(criFcRangeThreshold.Value ?? 28),
                    CriFcConfidenceThreshold = (double)(criFcConfidenceThreshold.Value ?? 0.20m),
                };
                dialog.Close();
            }
        };
        cancelButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(owner);
        return result;
    }

    private async Task<FontChoice?> ShowFontPickerAsync()
    {
        var searchBox = new TextBox
        {
            PlaceholderText = "Search fonts...",
            Margin = new Thickness(0, 0, 0, 8),
        };
        var fontList = new ListBox
        {
            ItemsSource = _installedFontFamilies,
            MinHeight = 220,
        };
        var selectedName = new TextBlock
        {
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 6),
        };
        FontWeight savedWeight = (FontWeight)(_sessionState.GridFontWeight ?? (int)FontWeight.Normal);
        var weightBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = GridFontWeightChoices,
            SelectedItem = GridFontWeightChoices.FirstOrDefault(choice => choice.Weight == savedWeight)
                ?? GridFontWeightChoices[1],
        };
        int savedSizePercent = _sessionState.GridFontSizePercent ?? 100;
        var sizeBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = GridFontSizePercentages.Select(value => $"{value}%").ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(GridFontSizePercentages, savedSizePercent)),
        };
        double savedThickness = _sessionState.GridFontThickness ?? 0.0;
        int savedThicknessIndex = Array.FindIndex(
            GridFontThicknessChoices,
            value => Math.Abs(value - savedThickness) < 0.001);
        var thicknessBox = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = GridFontThicknessChoices
                .Select(value => value == 0.0 ? "None" : $"+{value:0.0} px")
                .ToArray(),
            SelectedIndex = Math.Max(0, savedThicknessIndex),
        };
        StackPanel OptionColumn(string label, Control control) => new()
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = label, FontWeight = FontWeight.SemiBold },
                control,
            },
        };
        var optionsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 10,
            Margin = new Thickness(0, 10, 0, 0),
        };
        Control weightColumn = OptionColumn("Weight", weightBox);
        Control sizeColumn = OptionColumn("Size", sizeBox);
        Control thicknessColumn = OptionColumn("Extra thickness", thicknessBox);
        Grid.SetColumn(sizeColumn, 1);
        Grid.SetColumn(thicknessColumn, 2);
        optionsGrid.Children.Add(weightColumn);
        optionsGrid.Children.Add(sizeColumn);
        optionsGrid.Children.Add(thicknessColumn);

        // Layered copies, shifted in half-pixel steps, mirror how the grid thickens glyphs.
        var preview = new Grid();
        const string previewText =
            "TELETEXT PREVIEW\nABCDEFGHIJKLMNOPQRSTUVWXYZ\nabcdefghijklmnopqrstuvwxyz\n0123456789  ! ? . , : ;";
        for (int layer = 0; layer <= GridFontThicknessChoices.Length; layer++)
        {
            preview.Children.Add(new TextBlock
            {
                Text = previewText,
                FontSize = 24,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.White,
                Margin = new Thickness(layer * 0.5, 0, 0, 0),
            });
        }
        var previewBorder = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#181818")),
            BorderBrush = new SolidColorBrush(Color.Parse("#555555")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 10, 0, 12),
            MinHeight = 150,
            Child = new StackPanel
            {
                Children = { selectedName, preview },
            },
        };
        var okButton = new Button
        {
            Content = "OK",
            Width = 90,
            IsDefault = true,
            IsEnabled = false,
        };
        var cancelButton = new Button
        {
            Content = "Cancel",
            Width = 90,
            IsCancel = true,
        };
        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelButton, okButton },
        };
        var content = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto,Auto"),
            Margin = new Thickness(14),
        };
        content.Children.Add(searchBox);
        Grid.SetRow(fontList, 1);
        content.Children.Add(fontList);
        Grid.SetRow(optionsGrid, 2);
        content.Children.Add(optionsGrid);
        Grid.SetRow(previewBorder, 3);
        content.Children.Add(previewBorder);
        Grid.SetRow(buttonPanel, 4);
        content.Children.Add(buttonPanel);

        var dialog = new Window
        {
            Title = "Choose grid font",
            Width = 620,
            Height = 680,
            MinWidth = 480,
            MinHeight = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#242424")),
            Content = content,
        };

        void UpdatePreview()
        {
            if (fontList.SelectedItem is not FontChoice chosen) return;
            selectedName.Text = chosen.Name;
            FontWeight weight = (weightBox.SelectedItem as FontWeightChoice)?.Weight ?? FontWeight.Normal;
            double scale = GridFontSizePercentages[Math.Max(0, sizeBox.SelectedIndex)] / 100.0;
            double thickness = GridFontThicknessChoices[Math.Max(0, thicknessBox.SelectedIndex)];
            for (int layer = 0; layer < preview.Children.Count; layer++)
            {
                var layerText = (TextBlock)preview.Children[layer];
                layerText.FontFamily = chosen.Family;
                layerText.FontWeight = weight;
                layerText.FontSize = 24 * scale;
                layerText.IsVisible = layer * 0.5 <= thickness + 0.001;
            }
            okButton.IsEnabled = true;
        }

        fontList.SelectionChanged += (_, _) => UpdatePreview();
        weightBox.SelectionChanged += (_, _) => UpdatePreview();
        sizeBox.SelectionChanged += (_, _) => UpdatePreview();
        thicknessBox.SelectionChanged += (_, _) => UpdatePreview();
        searchBox.TextChanged += (_, _) =>
        {
            string query = searchBox.Text?.Trim() ?? string.Empty;
            fontList.ItemsSource = string.IsNullOrEmpty(query)
                ? _installedFontFamilies
                : _installedFontFamilies.Where(choice =>
                    choice.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        };
        okButton.Click += (_, _) =>
        {
            if (fontList.SelectedItem is FontChoice)
            {
                _sessionState.GridFontWeight =
                    (int)((weightBox.SelectedItem as FontWeightChoice)?.Weight ?? FontWeight.Normal);
                _sessionState.GridFontSizePercent = GridFontSizePercentages[Math.Max(0, sizeBox.SelectedIndex)];
                _sessionState.GridFontThickness = GridFontThicknessChoices[Math.Max(0, thicknessBox.SelectedIndex)];
            }
            dialog.Close(fontList.SelectedItem as FontChoice);
        };
        cancelButton.Click += (_, _) => dialog.Close(null);

        string? initial = _activeGridFontFamily;
        if (initial is not null)
            fontList.SelectedItem = _installedFontFamilies.FirstOrDefault(choice =>
                string.Equals(choice.Name, initial, StringComparison.OrdinalIgnoreCase));
        if (fontList.SelectedItem is null && _installedFontFamilies.Count > 0)
            fontList.SelectedIndex = 0;

        return await dialog.ShowDialog<FontChoice?>(this);
    }

    private void ApplyGridFont(string? requestedFamilyName, bool persist)
    {
        FontChoice? choice = _installedFontFamilies.FirstOrDefault(installedFont =>
            string.Equals(installedFont.Name, requestedFamilyName, StringComparison.OrdinalIgnoreCase));
        choice ??= PreferredGridFontNames
            .Select(preferredName => _installedFontFamilies.FirstOrDefault(installedFont =>
                string.Equals(installedFont.Name, preferredName, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(installedFont => installedFont is not null);
        choice ??= _installedFontFamilies.FirstOrDefault(installedFont =>
            string.Equals(
                installedFont.Name,
                FontManager.Current.DefaultFontFamily.Name,
                StringComparison.OrdinalIgnoreCase));
        choice ??= _installedFontFamilies.FirstOrDefault();
        if (choice is null) return;

        var weight = (FontWeight)(_sessionState.GridFontWeight ?? (int)FontWeight.Normal);
        double sizeScale = Math.Clamp(_sessionState.GridFontSizePercent ?? 100, 50, 150) / 100.0;
        double thickness = Math.Clamp(_sessionState.GridFontThickness ?? 0.0, 0.0, 2.0);
        SquashGrid.SetFontFamily(choice.Family, weight, sizeScale, thickness);
        BroadcastGrid.SetFontFamily(choice.Family, weight, sizeScale, thickness);
        _activeGridFontFamily = choice.Name;
        App.GridFontFamilyName = choice.Name;
        App.GridFontFamily = choice.Family;
        App.GridFontWeight = weight;
        App.GridFontSizeScale = sizeScale;
        App.GridFontThickness = thickness;

        if (persist || !string.Equals(
                requestedFamilyName,
                choice.Name,
                StringComparison.OrdinalIgnoreCase))
            _sessionState.GridFontFamily = choice.Name;
    }

    private async void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        bool hasUnsavedCapturedStream = HasUnsavedCapturedStream();
        if (_closeConfirmed || (!hasUnsavedCapturedStream && !_squashDirty))
        {
            CaptureSessionSelection();
            SaveSessionState();
            return;
        }

        e.Cancel = true;
        if (_closeDialogOpen) return;

        _closeDialogOpen = true;
        try
        {
            if (hasUnsavedCapturedStream)
            {
                UnsavedCaptureCloseChoice choice = await ConfirmUnsavedCapturedStreamOnCloseAsync();
                if (choice == UnsavedCaptureCloseChoice.Cancel) return;
                if (choice == UnsavedCaptureCloseChoice.Save
                    && !await SaveCapturedStreamAsync())
                    return;
            }

            if (_squashDirty)
            {
                UnsavedCaptureCloseChoice choice = await ConfirmUnsavedSquashOnCloseAsync(
                    "closing the application");
                if (choice == UnsavedCaptureCloseChoice.Cancel) return;
                if (choice == UnsavedCaptureCloseChoice.Save
                    && !await SaveSquashAsync(forcePicker: false))
                    return;
            }

            _closeConfirmed = true;
            Close();
        }
        finally
        {
            _closeDialogOpen = false;
        }
    }

    private enum UnsavedCaptureCloseChoice
    {
        Cancel,
        Discard,
        Save,
    }

    private async Task<UnsavedCaptureCloseChoice> ConfirmUnsavedCapturedStreamOnCloseAsync()
    {
        UnsavedCaptureCloseChoice choice = UnsavedCaptureCloseChoice.Cancel;
        var cancelButton = new Button { Content = "Cancel", Width = 90, IsCancel = true };
        var discardButton = new Button
        {
            Content = "Close without saving",
            Width = 155,
            Background = new SolidColorBrush(Color.Parse("#B42318")),
            Foreground = Brushes.White,
        };
        var saveButton = new Button { Content = "Save…", Width = 90, IsDefault = true };
        var dialog = new Window
        {
            Title = "Unsaved captured stream",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"The Untitled full broadcast contains {_broadcastPackets.Count:N0} captured packets. Save it before closing?",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, discardButton, saveButton },
                    },
                },
            },
        };
        cancelButton.Click += (_, _) => dialog.Close();
        discardButton.Click += (_, _) =>
        {
            choice = UnsavedCaptureCloseChoice.Discard;
            dialog.Close();
        };
        saveButton.Click += (_, _) =>
        {
            choice = UnsavedCaptureCloseChoice.Save;
            dialog.Close();
        };
        await dialog.ShowDialog(this);
        return choice;
    }

    private async Task<UnsavedCaptureCloseChoice> ConfirmUnsavedSquashOnCloseAsync(
        string action)
    {
        UnsavedCaptureCloseChoice choice = UnsavedCaptureCloseChoice.Cancel;
        var closeButton = new Button
        {
            Content = "Close without saving",
            Width = 155,
            Background = new SolidColorBrush(Color.Parse("#B42318")),
            Foreground = Brushes.White,
        };
        var saveButton = new Button { Content = "Save…", Width = 90, IsDefault = true };
        var cancelButton = new Button
        {
            Content = "Cancel",
            Width = 90,
            IsCancel = true,
        };
        var dialog = new Window
        {
            Title = "Unsaved pages",
            Width = 470,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"The edited Squashed pages have not been saved. Save them before {action}?",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, closeButton, saveButton },
                    }
                }
            }
        };
        closeButton.Click += (_, _) =>
        {
            choice = UnsavedCaptureCloseChoice.Discard;
            dialog.Close();
        };
        saveButton.Click += (_, _) =>
        {
            choice = UnsavedCaptureCloseChoice.Save;
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        return choice;
    }

    private async void OnCloseSquashedPageClicked(object? sender, RoutedEventArgs e)
    {
        if (!SquashPaneGrid.IsVisible || !_squashFileOpen) return;

        if (_squashDirty)
        {
            UnsavedCaptureCloseChoice choice = await ConfirmUnsavedSquashOnCloseAsync(
                "closing the Squashed page");
            if (choice == UnsavedCaptureCloseChoice.Cancel) return;
            if (choice == UnsavedCaptureCloseChoice.Save
                && !await SaveSquashAsync(forcePicker: false))
                return;
        }

        _squashStore.Clear();
        _squashPackets.Clear();
        ClearSquashPane();
        _squashFilePath = null;
        _sessionState.SquashFilePath = null;
        _sessionState.SquashMagazine = null;
        _sessionState.SquashPage = null;
        _sessionState.SquashSubpage = null;
        SetSquashDirty(false);

        if (_broadcastFileOpen)
        {
            _squashPaneEstablished = false;
            BroadcastGrid.IsActive = true;
            SquashGrid.IsActive = false;
            UpdateWorkspacePaneVisibility();
        }
        else
        {
            _squashPaneEstablished = true;
            InitializeBlankSquashDocument();
        }

        SaveSessionState();
    }

    private async void OnCloseFullBroadcastClicked(object? sender, RoutedEventArgs e)
    {
        if (!_broadcastFileOpen) return;

        if (HasUnsavedCapturedStream())
        {
            UnsavedCaptureCloseChoice choice = await ConfirmUnsavedCapturedStreamOnCloseAsync();
            if (choice == UnsavedCaptureCloseChoice.Cancel) return;
            if (choice == UnsavedCaptureCloseChoice.Save
                && !await SaveCapturedStreamAsync())
                return;
        }

        _store.Clear();
        _broadcastPackets.Clear();
        ResetBroadcastSampleRange();
        ClearBroadcastPane();
        BroadcastPaneGrid.IsVisible = false;
        _sessionState.BroadcastFilePath = null;
        _sessionState.BroadcastMagazine = null;
        _sessionState.BroadcastPage = null;
        _sessionState.BroadcastSubpage = null;
        _sessionState.BroadcastVersion = null;
        _sessionState.BroadcastRangeStartPacket = null;
        _sessionState.BroadcastRangeEndPacketExclusive = null;
        _sessionState.BroadcastRangeEndSampleHeaderPacket = null;

        if (!_squashPaneEstablished)
        {
            _squashPaneEstablished = true;
            if (!_squashFileOpen)
                InitializeBlankSquashDocument();
        }

        SquashGrid.IsActive = true;
        BroadcastGrid.IsActive = false;
        UpdateWorkspacePaneVisibility();
        UpdateNavigationButtons();
        SaveSessionState();
    }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (VideoBookmarkTextBox.IsKeyboardFocusWithin || IsFastextEditorFocused())
            return;

        var activeGrid = IsActiveGrid();
        if (activeGrid == null) return;

        bool commandModifier = e.KeyModifiers.HasFlag(KeyModifiers.Control)
            || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        bool shiftModifier = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (activeGrid == SquashGrid && shiftModifier)
            SquashGrid.RecoveryBrowseActive = true;

        if (commandModifier && e.Key == Key.O)
        {
            e.Handled = true;
            await OpenSquashFileAsync();
            return;
        }

        if (commandModifier && e.Key == Key.S)
        {
            e.Handled = true;
            await SaveSquashAsync(forcePicker: false);
            return;
        }

        if (commandModifier && e.Key == Key.N)
        {
            e.Handled = true;
            await CreateNewPageAsync();
            return;
        }

        if (commandModifier && e.Key == Key.F)
        {
            e.Handled = true;
            ShowFindInPage(allPages: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            return;
        }

        if (commandModifier && e.Key == Key.A)
        {
            e.Handled = true;
            SelectAllCells(activeGrid);
            return;
        }

        if (commandModifier && e.Key == Key.C)
        {
            e.Handled = true;
            byte[]? copiedBlock = await CopyActiveSelectionAsync();
            if (activeGrid == BroadcastGrid
                && e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                && copiedBlock is not null)
            {
                PasteByteBlockIntoSquash(
                    copiedBlock,
                    BroadcastGrid.SelectedColumn,
                    BroadcastGrid.SelectedRow,
                    updateSquashSelection: false);
            }
            return;
        }

        if (commandModifier && e.Key == Key.V)
        {
            e.Handled = true;
            await PasteIntoActiveGridAsync();
            return;
        }

        if (commandModifier && e.Key == Key.Z)
        {
            e.Handled = true;
            if (activeGrid == SquashGrid)
            {
                if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) RedoCurrentPage();
                else UndoCurrentPage();
            }
            else
            {
                await WarnBroadcastReadOnlyAsync();
            }
            return;
        }

        bool pageNavigationModifier = OperatingSystem.IsMacOS()
            ? e.KeyModifiers.HasFlag(KeyModifiers.Meta)
            : e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (pageNavigationModifier && e.Key is Key.Left or Key.Right)
        {
            bool navigateNext = e.Key == Key.Right;
            bool navigationEnabled = navigateNext
                ? NextPageMenuItem.IsEnabled
                : PreviousPageMenuItem.IsEnabled;
            if (navigationEnabled)
                NavigateActivePane(navigateNext ? 1 : -1);

            // Avalonia's Linux Menu displays these InputGestures but does not
            // consistently invoke them. Consume the routed key here so the Menu
            // cannot also move focus or trigger the command a second time.
            e.Handled = true;
            return;
        }

        // Do not turn unhandled Ctrl/Cmd shortcuts into printable characters.
        if (commandModifier) return;

        if (!commandModifier && activeGrid == SquashGrid && shiftModifier
            && e.Key is Key.Left or Key.Right)
        {
            e.Handled = true;
            BrowseSelectedBlockVersion(e.Key == Key.Right ? 1 : -1);
            return;
        }

        int deltaX = e.Key == Key.Left ? -1 : e.Key == Key.Right ? 1 : 0;
        int deltaY = e.Key == Key.Up ? -1 : e.Key == Key.Down ? 1 : 0;
        if (deltaX != 0 || deltaY != 0)
        {
            int column = Math.Clamp(activeGrid.SelectedColumn + deltaX, 0, 39);
            int verticalStep = deltaY > 0 && activeGrid.IsLinkedDoubleHeightSelection
                ? activeGrid.SelectionHeight
                : deltaY;
            int row = Math.Clamp(activeGrid.SelectedRow + verticalStep, 0, 24);
            activeGrid.SetSelectionSize(1, 1);
            activeGrid.MoveSelectionTo(column, row);
            e.Handled = true;
            return;
        }

        if (activeGrid == BroadcastGrid && IsEditingKey(e))
        {
            e.Handled = true;
            await WarnBroadcastReadOnlyAsync();
            return;
        }

        if (activeGrid != SquashGrid) return;

        if (e.Key == Key.Back)
        {
            e.Handled = true;
            DeletePreviousCell();
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            int nextRow = Math.Min(activeGrid.SelectedRow + 1, 24);
            activeGrid.SetSelectionSize(1, 1);
            activeGrid.MoveSelectionTo(0, nextRow);
            return;
        }

        // A precomposed Unicode letter is stored as its plain G0 base character plus
        // a Level 1.5 X/26 diacritical enhancement. Ordinary printable G0 input keeps
        // the existing direct Level-1 path.
        bool isLevel15Diacritic = TryGetLevel15Diacritic(e, out char actualChar, out int diacritical);
        if (!isLevel15Diacritic && !TryGetTeletextCharacter(e, out actualChar)) return;
        e.Handled = true;

        int x = activeGrid.SelectedColumn;  // horizontal (0-39)
        int y = activeGrid.SelectedRow;     // vertical (0-24)

        // Write, resize selection to 1x1, advance
        if (x >= 0 && x < 40 && y >= 0 && y < 25)
        {
            var page = activeGrid.Page;
            if (page != null)
            {
                EnsurePageHistory(page);
                bool mosaicModeBeforeCell = IsMosaicModeBeforeCell(page, x, y);
                // Space always removes a spacing control code from the selected
                // cell, even when an earlier mosaic colour code left graphics
                // mode active for this position. Re-decode the complete row so
                // all following cells immediately reflect the removed attribute.
                if (actualChar == ' ' && IsControlCodeAtCell(page, x, y))
                {
                    byte[] raw = (byte[])page.RawRows[y]!.Clone();
                    raw[2 + x] = WithOddParity(0x20);
                    PageAssembler.ApplyRow(page, y, raw);
                    PageAssembler.ApplyLevel15Enhancements(page);
                    CommitPageEdit(page);
                    activeGrid.InvalidateVisual();
                    return;
                }

                // Match QTeletextMaker's input model: lower-case q/w/a/s/z/x
                // edit the sixels, while Shift produces an upper-case G0 code in
                // the 0x40-0x5F blast-through range and types it normally.
                bool isBlastThroughInput = mosaicModeBeforeCell
                    && shiftModifier
                    && char.ToUpperInvariant(actualChar) is >= '\x40' and <= '\x5F';
                if (isBlastThroughInput)
                    actualChar = char.ToUpperInvariant(actualChar);
                if (mosaicModeBeforeCell && !isBlastThroughInput)
                {
                    // G0 columns 4 and 5 (0x40-0x5F) are valid blast-through
                    // characters even while graphics mode is active. Space removes
                    // such a character by restoring the empty G1 mosaic code. Do
                    // not give Space any meaning on ordinary mosaic cells, so the
                    // existing sixel editing workflow remains unchanged.
                    if (actualChar == ' ' && IsBlastThroughCharacterAtCell(page, x, y))
                    {
                        byte[] raw = (byte[])page.RawRows[y]!.Clone();
                        raw[2 + x] = WithOddParity(0x20);
                        PageAssembler.ApplyRow(page, y, raw);
                        PageAssembler.ApplyLevel15Enhancements(page);
                        CommitPageEdit(page);
                        activeGrid.InvalidateVisual();
                        return;
                    }

                    char c = char.ToUpperInvariant(actualChar);
                    int bit = c == 'Q' ? 0 : c == 'A' ? 2 : c == 'Z' ? 4 : c == 'W' ? 1 : c == 'S' ? 3 : c == 'X' ? 5 : -1;
                    if (bit < 0) return;
                    int payloadIndex = (y == 0) ? (2 + x) : (2 + x);
                    byte oldPattern = page.Grid[x, y].MosaicPattern;
                    byte newPattern = (byte)(oldPattern ^ (1 << bit));
                    if (!(y == 0 && x < 8) && payloadIndex >= 2 && payloadIndex < 42)
                    {
                        byte[] raw = page.RawRows[y] is { } existing
                            ? (byte[])existing.Clone()
                            : CreateBlankPacket(page, y);
                        byte mosaicCode = newPattern < 32
                            ? (byte)(0x20 + newPattern)
                            : (byte)(0x60 + (newPattern - 32));
                        raw[payloadIndex] = WithOddParity(mosaicCode);
                        PageAssembler.ApplyRow(page, y, raw);
                    }
                    var cell = page.Grid[x, y];
                    cell.IsMosaic = true; cell.MosaicPattern = newPattern; cell.Character = ' ';
                    page.Grid[x, y] = cell;
                    PageAssembler.ApplyLevel15Enhancements(page);
                    CommitPageEdit(page);
                    activeGrid.InvalidateVisual();
                    return;
                }

                if (isLevel15Diacritic
                    && !TrySetLevel15DiacriticReplacingCorruptPackets(
                        page, x, y, actualChar, diacritical, out string enhancementError))
                {
                    PlaySystemErrorSound();
                    await ShowEnhancementErrorAsync("Cannot add diacritic", enhancementError, page);
                    return;
                }

                page.Grid[x, y].Character = actualChar;

                // Update raw packet correctly: header (row 0) payload starts at grid col 8
                if (!(y == 0 && x < 8))
                {
                    byte[] raw = page.RawRows[y] is { } existing
                        ? (byte[])existing.Clone()
                        : CreateBlankPacket(page, y);
                    int payloadIndex = (y == 0) ? (2 + x) : (2 + x);
                    if (payloadIndex >= 2 && payloadIndex < 42)
                    {
                        byte code = actualChar == ' ' ? (byte)0x20 : (byte)actualChar;
                        raw[payloadIndex] = WithOddParity(code);
                    }
                    PageAssembler.ApplyRow(page, y, raw);
                }

                CommitPageEdit(page);
                if (await TryActivateReeseEasterEggAsync(page))
                    activeGrid.InvalidateVisual();
                if (isLevel15Diacritic)
                {
                    UpdateEnhancementList(page);
                    _ = activeGrid.FlashDiacriticConfirmationAsync(x, y);
                }
                activeGrid.InvalidateVisual();
            }
        }

        // Resize selection to single cell at new position
        activeGrid.SetSelectionSize(1, 1);

        // Advance horizontally (wrap at end of line)
        x++;
        if (x >= 40)
        {
            x = 0;
            y++;
        }

        // Stop at bottom-right corner (past last cell)
        if (y >= 25) return;

        activeGrid.MoveSelectionTo(x, y);
    }

    private async Task<bool> TryActivateReeseEasterEggAsync(TeletextPage page)
    {
        if (_reeseEasterEggTriggered
            || !SquashPaneGrid.IsVisible
            || !_squashFileOpen
            || _broadcastFileOpen
            || BroadcastPaneGrid.IsVisible
            || !ReferenceEquals(SquashGrid.Page, page)
            || !string.IsNullOrWhiteSpace(_squashFilePath)
            || _squashPackets.Count != 0
            || _squashStore.TotalInstanceCount != 1
            || page.Magazine != 1
            || page.PageNumber != 0x00
            || page.SubPage != 0x0000
            || page.EnhancementPackets.Count != 0
            || page.FastextPacket is not null
            || !PageContainsOnlyExactReeseInFirstRow(page))
            return false;

        Dictionary<int, byte[]> assetRows;
        try
        {
            assetRows = ReadReeseAssetRows();
        }
        catch
        {
            return false;
        }

        if (assetRows.Count < 25
            || Enumerable.Range(0, 25).Any(row => !assetRows.ContainsKey(row)))
            return false;

        _reeseEasterEggTriggered = true;
        EnsurePageHistory(page);
        for (int row = 0; row < 25; row++)
        {
            byte[] assetPacket = assetRows[row];

            byte[] targetPacket = page.RawRows[row] is { Length: 42 } existing
                ? (byte[])existing.Clone()
                : CreateBlankPacket(page, row);
            int payloadOffset = row == 0 ? 10 : 2;
            Array.Copy(assetPacket, payloadOffset, targetPacket, payloadOffset, 42 - payloadOffset);
            PageAssembler.ApplyRow(page, row, targetPacket);
        }

        PageAssembler.ApplyLevel15Enhancements(page);

        // Deliberate easter-egg-only display lie: X/0 cannot store arbitrary text
        // in columns 0-7. Overlay the intended signature after decoding without
        // changing the asset's raw packet or the normal decoder.
        const string signature = "Reese, Kyle";
        for (int column = 0; column < signature.Length; column++)
        {
            Cell cell = page.Grid[column, 0];
            cell.Character = signature[column];
            page.Grid[column, 0] = cell;
        }

        CommitPageEdit(page);
        UpdateFastextToolbars();

        try
        {
            await using Stream t800Stream = AssetLoader.Open(
                new Uri("avares://TeletextRecoveReese/Assets/t800t42.t42"));
            await LoadBroadcastStreamAsync(t800Stream, filePath: null);
            if (BroadcastGrid.Page is { } t800Page)
            {
                const string t800Header = "T-8";
                const int sixthHeaderField = 5;
                for (int index = 0; index < t800Header.Length; index++)
                {
                    int column = sixthHeaderField + index;
                    Cell cell = t800Page.Grid[column, 0];
                    cell.Character = t800Header[index];
                    t800Page.Grid[column, 0] = cell;
                }
                BroadcastGrid.InvalidateVisual();
            }
            BroadcastEditToolbar.IsVisible = false;
            FitWindowToContent();
        }
        catch
        {
            // The left-side easter egg remains valid even if an installation is
            // missing the optional companion broadcast resource.
        }

        return true;
    }

    private static bool PageContainsOnlyExactReeseInFirstRow(TeletextPage page)
    {
        var content = new StringBuilder(5);
        for (int column = 0; column < 40; column++)
        {
            char value = page.Grid[column, 0].Character;
            if (value == ' ' || value == '\0')
                continue;
            if (content.Length == 5)
                return false;
            content.Append(value);
        }

        // No hidden content may exist below the first displayed row.
        for (int row = 1; row < 25; row++)
        {
            if (page.RawRows[row] is not { Length: 42 } packet)
                return false;
            for (int offset = 2; offset < 42; offset++)
            {
                byte value = (byte)(packet[offset] & 0x7F);
                if (value != 0x20)
                    return false;
            }
        }

        return content.ToString().Equals("Reese", StringComparison.Ordinal);
    }

    private static Dictionary<int, byte[]> ReadReeseAssetRows()
    {
        var rows = new Dictionary<int, byte[]>();
        using Stream stream = AssetLoader.Open(
            new Uri("avares://TeletextRecoveReese/Assets/kyle_reese.t42"));
        while (stream.Position + 42 <= stream.Length)
        {
            var packet = new byte[42];
            stream.ReadExactly(packet);
            if (TryDecodePacketAddress(packet, out _, out int row) && row <= 24)
                rows[row] = packet;
        }
        return rows;
    }

    private bool TrySetLevel15DiacriticReplacingCorruptPackets(
        TeletextPage page,
        int column,
        int row,
        char baseCharacter,
        int diacritical,
        out string error)
    {
        error = string.Empty;
        if (PageAssembler.TrySetLevel15Diacritic(
                page, column, row, baseCharacter, diacritical, out error))
            return true;

        if (!error.Contains("uncorrectable triplet", StringComparison.OrdinalIgnoreCase))
            return false;

        return PageAssembler.TryInsertLevel15DiacriticRawPreserving(
            page, column, row, baseCharacter, diacritical, out error);
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.LeftShift or Key.RightShift)
            && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return;

        SquashGrid.RecoveryBrowseActive = false;
        if (_blockBrowseHasPendingEdit && SquashGrid.Page is { } page)
            CommitPageEdit(page);
        _blockBrowseHasPendingEdit = false;
        ResetBlockVersionBrowse();
    }

    private bool IsFastextEditorFocused() =>
        _squashFastextPageFields.Any(field => field?.IsKeyboardFocusWithin == true)
        || _squashFastextSubpageFields.Any(field => field?.IsKeyboardFocusWithin == true);

    private void BrowseSelectedBlockVersion(int direction)
    {
        if (SquashGrid.Page is not { } squashPage) return;
        var address = (squashPage.Magazine, squashPage.PageNumber, squashPage.SubPage);
        var versions = _store.GetInstances(address.Magazine, address.PageNumber, address.SubPage);
        if (versions.Count == 0)
        {
            _ = SquashGrid.FlashRecoveryBoundaryAsync();
            return;
        }

        int column = Math.Clamp(SquashGrid.SelectedColumn, 0, 39);
        int row = Math.Clamp(SquashGrid.SelectedRow, 0, 24);
        int width = Math.Min(Math.Max(SquashGrid.SelectionWidth, 1), 40 - column);
        int height = Math.Min(Math.Max(SquashGrid.SelectionHeight, 1), 25 - row);
        bool sameBlock = _blockBrowseAddress == address
            && _blockBrowseColumn == column && _blockBrowseRow == row
            && _blockBrowseWidth == width && _blockBrowseHeight == height;
        if (!sameBlock)
        {
            _blockBrowseAddress = address;
            _blockBrowseColumn = column;
            _blockBrowseRow = row;
            _blockBrowseWidth = width;
            _blockBrowseHeight = height;
            _blockBrowseVersionIndex = direction > 0 ? -1 : versions.Count;
            EnsurePageHistory(squashPage);
        }

        int targetVersion = _blockBrowseVersionIndex + direction;
        if (targetVersion < 0 || targetVersion >= versions.Count)
        {
            _ = SquashGrid.FlashRecoveryBoundaryAsync();
            return;
        }

        byte[] block = CreateByteBlock(
            GetBroadcastPage(versions[targetVersion]),
            column,
            row,
            width,
            height);
        PasteByteBlockIntoSquash(
            block,
            column,
            row,
            updateSquashSelection: false,
            commitEdit: false);
        _blockBrowseVersionIndex = targetVersion;
        _blockBrowseHasPendingEdit = true;
        SelectBroadcastAddress(address, targetVersion, persistRecentPosition: false);
        _ = SquashGrid.ShowSelectionStatusAsync($"v{targetVersion + 1}/{versions.Count}");
    }

    private void ResetBlockVersionBrowse()
    {
        _blockBrowseVersionIndex = -1;
        _blockBrowseAddress = null;
        _blockBrowseColumn = -1;
        _blockBrowseRow = -1;
        _blockBrowseWidth = 0;
        _blockBrowseHeight = 0;
    }

    private static void SelectAllCells(TeletextGridControl grid)
    {
        grid.MoveSelectionTo(0, 0);
        grid.SetSelectionSize(40, 25);
    }

    private async Task<byte[]?> CopyActiveSelectionAsync()
    {
        TeletextGridControl? grid = IsActiveGrid();
        if (grid is null) return null;
        return await CopySelectionAsync(grid);
    }

    private async Task PasteIntoActiveGridAsync()
    {
        if (IsActiveGrid() == SquashGrid)
            await PasteSelectionAsync();
        else if (IsActiveGrid() == BroadcastGrid)
            await WarnBroadcastReadOnlyAsync();
    }

    private void OnSelectAllClicked(object? sender, RoutedEventArgs e)
    {
        if (IsActiveGrid() is { } grid) SelectAllCells(grid);
    }

    private async void OnCopyClicked(object? sender, RoutedEventArgs e) =>
        await CopyActiveSelectionAsync();

    private async void OnPasteClicked(object? sender, RoutedEventArgs e) =>
        await PasteIntoActiveGridAsync();

    private void OnFindInPageClicked(object? sender, RoutedEventArgs e) => ShowFindInPage(allPages: false);

    private void OnNativeFindInPageClicked(object? sender, EventArgs e) => ShowFindInPage(allPages: false);

    private void OnFindInAllPagesClicked(object? sender, RoutedEventArgs e) => ShowFindInPage(allPages: true);

    private void OnNativeFindInAllPagesClicked(object? sender, EventArgs e) => ShowFindInPage(allPages: true);

    private Window? _findInPageWindow;
    private bool _findInAllPages;
    private Action? _updateFindMode;

    private readonly record struct FindTarget(
        (int magazine, int page, int subpage) Address, int Version, PageInstance Instance);

    /// <summary>A page in the Find in all pages list, with its broadcast versions that match.</summary>
    private sealed record FindResultRow(
        (int magazine, int page, int subpage) Address,
        IReadOnlyList<int> MatchingVersions,
        int MatchCount,
        int Versions,
        string Context)
    {
        public override string ToString()
        {
            string address = $"P{Address.magazine}{Address.page:X2}-{Address.subpage:X4}";
            string count = MatchCount == 1 ? "1 match" : $"{MatchCount:N0} matches";
            string versions = Versions > 1 ? $" in {MatchingVersions.Count} of {Versions} versions" : string.Empty;
            return $"{address}   {count}{versions}\n    {Context}";
        }
    }

    /// <summary>
    /// Every page of the active pane in page order: squashed pages, or every
    /// version of every broadcast page.
    /// </summary>
    private (List<FindTarget> Targets, Func<FindTarget, TeletextPage?> PageOf) GetFindTargets(
        TeletextGridControl grid)
    {
        bool squash = grid == SquashGrid;
        PageStore store = squash ? _squashStore : _store;
        var targets = new List<FindTarget>();
        foreach (var address in store.GetKnownAddresses())
        {
            var instances = store.GetInstances(address.magazine, address.page, address.subpage);
            // A squashed address shows only its first instance.
            int versions = squash ? Math.Min(instances.Count, 1) : instances.Count;
            for (int version = 0; version < versions; version++)
                targets.Add(new FindTarget(address, version, instances[version]));
        }
        if (squash) return (targets, target => target.Instance.Page);

        byte[][] packets = _broadcastPackets.ToArray();
        return (targets, target =>
        {
            // Only the shown version is kept decoded; decode the others into a scratch page.
            var page = new TeletextPage
            {
                Magazine = target.Instance.Magazine,
                PageNumber = target.Instance.PageNumber,
                SubPage = target.Instance.Subpage,
            };
            for (int row = 0; row < 26; row++)
            {
                int packetIndex = target.Instance.BroadcastRowPacketIndices[row];
                if (packetIndex >= 0 && packetIndex < packets.Length)
                    PageAssembler.ApplyRow(page, row, packets[packetIndex], packetIndex);
            }
            return page;
        });
    }

    /// <summary>Counts every match in the active pane, one row per page.</summary>
    private async Task<(List<FindResultRow> Rows, int Matches)> FindAllPagesAsync(
        TeletextGridControl grid, Func<TeletextPage, IReadOnlyList<TeletextTextMatch>> search,
        IProgress<int> progress)
    {
        var (targets, pageOf) = GetFindTargets(grid);
        (List<FindResultRow>, int) Scan()
        {
            var rows = new List<FindResultRow>();
            int total = 0, searched = 0, reported = -1;
            foreach (var group in targets.GroupBy(target => target.Address))
            {
                int matches = 0, versions = 0;
                var matchingVersions = new List<int>();
                string context = string.Empty;
                foreach (FindTarget target in group)
                {
                    versions++;
                    int percent = (int)(100L * searched++ / Math.Max(targets.Count, 1));
                    if (percent != reported) progress.Report(reported = percent);
                    if (pageOf(target) is not { } page || search(page) is not { Count: > 0 } found) continue;
                    matches += found.Count;
                    if (matchingVersions.Count == 0)
                        context = TeletextPageSearch.RowText(page, found[0].Row).Trim();
                    matchingVersions.Add(target.Version);
                }
                if (matchingVersions.Count == 0) continue;
                total += matches;
                rows.Add(new FindResultRow(group.Key, matchingVersions, matches, versions, context));
            }
            return (rows, total);
        }
        return await Task.Run(Scan);
    }

    private static string FindWindowTitle(bool allPages) => allPages ? "Find in all pages" : "Find";

    /// <summary>
    /// One find window serves both commands; opening it with the other command
    /// switches what it searches and keeps the text.
    /// </summary>
    private void ShowFindInPage(bool allPages)
    {
        _findInAllPages = allPages;
        if (_findInPageWindow is { } open)
        {
            open.Title = FindWindowTitle(allPages);
            _updateFindMode?.Invoke();
            open.Activate();
            return;
        }

        var query = new TextBox { Watermark = "Text on the page" };
        var matchCase = new CheckBox { Content = "Match case" };
        var matchDiacritics = new CheckBox { Content = "Match diacritics" };
        ToolTip.SetTip(matchDiacritics, "When off, c also finds č and ć");
        var previous = new Button { Content = "Previous", MinWidth = 90 };
        var next = new Button { Content = "Next", MinWidth = 90, IsDefault = true };
        var close = new Button { Content = "Close", MinWidth = 90, IsCancel = true };
        var findAll = new Button { Content = "Find all", MinWidth = 90 };
        ToolTip.SetTip(findAll, "Lists every page with a match");
        // Fixed width with trimmed one-line texts, so status changes never resize the window.
        var status = new TextBlock
        {
            Foreground = Brushes.LightGray,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MinHeight = 18,
        };
        var resultSummary = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var results = new ListBox { Height = 280 };
        var resultPanel = new StackPanel { Spacing = 8, Children = { resultSummary, results } };
        var window = new Window
        {
            Title = FindWindowTitle(allPages),
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18),
                Spacing = 12,
                Children =
                {
                    query,
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            new StackPanel
                            {
                                Orientation = Orientation.Horizontal,
                                Spacing = 16,
                                VerticalAlignment = VerticalAlignment.Center,
                                Children = { matchCase, matchDiacritics },
                            },
                            new Border { [Grid.ColumnProperty] = 1, Child = findAll },
                        },
                    },
                    status,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { previous, next, close },
                    },
                    resultPanel,
                },
            },
        };

        bool searching = false;
        bool restartResult = false;
        bool resultStepBackward = false;
        void UpdateButtons()
        {
            bool resultChosen = results.SelectedItem is FindResultRow;
            findAll.IsEnabled = !searching;
            previous.IsEnabled = next.IsEnabled = !searching && (!_findInAllPages || resultChosen);
            findAll.IsDefault = _findInAllPages;
            next.IsDefault = !_findInAllPages;
        }

        void ShowResultPage(TeletextGridControl grid, (int magazine, int page, int subpage) address, int version)
        {
            if (grid == SquashGrid) SelectSquashAddress(address);
            else SelectBroadcastAddress(address, version);
            grid.IsActive = true;
            (grid == SquashGrid ? BroadcastGrid : SquashGrid).IsActive = false;
        }

        // In Find in all pages, Previous and Next move through the matches of the
        // page chosen in the list and then through its other matching versions.
        void Find(bool forward)
        {
            if (searching) return;
            FindResultRow? row = null;
            TeletextGridControl? grid;
            if (_findInAllPages)
            {
                row = results.SelectedItem as FindResultRow;
                grid = results.Tag as TeletextGridControl;
                if (row is null || grid is null)
                {
                    status.Text = "Use Find all and choose a page";
                    return;
                }
            }
            else
            {
                grid = IsActiveGrid();
            }
            string text = query.Text ?? string.Empty;
            if (text.Length == 0)
            {
                status.Text = Hint();
                return;
            }
            bool caseSensitive = matchCase.IsChecked == true;
            bool diacritics = matchDiacritics.IsChecked == true;
            IReadOnlyList<TeletextTextMatch> Search(TeletextPage searched) =>
                TeletextPageSearch.Find(searched, text, caseSensitive, diacritics);
            int ShownVersion() => grid == SquashGrid ? 0 : Math.Max(VersionComboBox.SelectedIndex, 0);

            // Continue from the selection, so Next after a match moves on to the following one.
            int position = grid?.Page is null ? -1 : grid.SelectedRow * TeletextLayout.Columns + grid.SelectedColumn;
            if (row is not null)
            {
                bool onRow = (grid == SquashGrid ? TryGetSquashAddress(out var shown) : TryGetBroadcastAddress(out shown))
                    && shown == row.Address && row.MatchingVersions.Contains(ShownVersion());
                if (restartResult || !onRow)
                {
                    ShowResultPage(grid!, row.Address, forward ? row.MatchingVersions[0] : row.MatchingVersions[^1]);
                    position = forward ? -1 : int.MaxValue;
                }
                restartResult = false;
            }
            if (grid?.Page is not { } page)
            {
                status.Text = "No page is open";
                return;
            }

            static int Position(TeletextTextMatch match) => match.Row * TeletextLayout.Columns + match.Column;
            IReadOnlyList<TeletextTextMatch> matches = Search(page);
            int index = forward
                ? matches.ToList().FindIndex(match => Position(match) > position)
                : matches.ToList().FindLastIndex(match => Position(match) < position);
            if (index < 0 && row is not null)
            {
                int target = Math.Max(row.MatchingVersions.ToList().IndexOf(ShownVersion()), 0) + (forward ? 1 : -1);
                if (target < 0 || target >= row.MatchingVersions.Count)
                {
                    // Past the page's last (or first) match: continue on the next
                    // (or previous) page in the list, wrapping around.
                    int count = results.ItemCount;
                    int nextRow = ((results.SelectedIndex + (forward ? 1 : -1)) % count + count) % count;
                    if (nextRow == results.SelectedIndex)
                    {
                        restartResult = true;
                        Find(forward);
                        return;
                    }
                    resultStepBackward = !forward;
                    results.SelectedIndex = nextRow;
                    results.ScrollIntoView(results.SelectedItem!);
                    return;
                }
                ShowResultPage(grid, row.Address, row.MatchingVersions[target]);
                matches = grid.Page is { } version ? Search(version) : [];
            }
            if (matches.Count == 0)
            {
                status.Text = "No matches";
                return;
            }
            if (index < 0) index = forward ? 0 : matches.Count - 1;

            TeletextTextMatch match = matches[index];
            grid.MoveSelectionTo(match.Column, match.Row);
            grid.SetSelectionSize(match.Length, 1);
            string where = string.Empty;
            if (row is not null)
            {
                where = $"P{row.Address.magazine}{row.Address.page:X2}-{row.Address.subpage:X4}";
                if (grid == BroadcastGrid) where += $" v{ShownVersion()}";
                where += ": ";
            }
            status.Text = $"{where}{index + 1} of {matches.Count}";
            if (row is { MatchingVersions.Count: > 1 })
                status.Text += $" · version {row.MatchingVersions.ToList().IndexOf(ShownVersion()) + 1} of {row.MatchingVersions.Count}";
        }

        async void FindAll()
        {
            if (searching) return;
            TeletextGridControl? grid = IsActiveGrid();
            string text = query.Text ?? string.Empty;
            if (grid is null || text.Length == 0) return;
            bool caseSensitive = matchCase.IsChecked == true;
            bool diacritics = matchDiacritics.IsChecked == true;
            searching = true;
            string? message = null;
            UpdateButtons();
            status.Text = "Searching… 0%";
            try
            {
                var progress = new Progress<int>(percent =>
                {
                    if (searching) status.Text = $"Searching… {percent}%";
                });
                var (rows, total) = await FindAllPagesAsync(
                    grid, page => TeletextPageSearch.Find(page, text, caseSensitive, diacritics), progress);
                results.Tag = grid;
                results.ItemsSource = rows;
                int versions = rows.Sum(row => row.MatchingVersions.Count);
                resultSummary.Text =
                    $"{total:N0} {(total == 1 ? "match" : "matches")} on {rows.Count:N0} {(rows.Count == 1 ? "page" : "pages")}"
                    + (versions > rows.Count ? $" ({versions:N0} versions)" : string.Empty);
                // The window grows for the list only once there is something in it.
                resultPanel.IsVisible = rows.Count > 0;
                if (rows.Count == 0) message = $"No matches for \"{text}\"";
            }
            finally
            {
                searching = false;
                status.Text = message ?? Hint();
                UpdateButtons();
            }
        }

        results.SelectionChanged += (_, _) =>
        {
            UpdateButtons();
            if (results.SelectedItem is not FindResultRow) return;
            // Show the first match of the chosen page (the last when Previous
            // stepped back onto it); Next continues from there.
            restartResult = true;
            bool forward = !resultStepBackward;
            resultStepBackward = false;
            Find(forward);
        };
        string Hint() => !_findInAllPages
            ? "Search the text on the current page"
            : results.ItemCount > 0 && results.SelectedItem is null
                ? "Choose a page to step through its matches"
                : "Search every page with Find all";

        void UpdateMode()
        {
            status.Text = Hint();
            findAll.IsVisible = _findInAllPages;
            resultPanel.IsVisible = _findInAllPages && results.ItemCount > 0;
            UpdateButtons();
        }
        _updateFindMode = UpdateMode;
        UpdateMode();
        findAll.Click += (_, _) => FindAll();
        next.Click += (_, _) => Find(forward: true);
        previous.Click += (_, _) => Find(forward: false);
        close.Click += (_, _) => window.Close();
        query.TextChanged += (_, _) => status.Text = Hint();
        // Tunnel so Shift+Enter is handled before the default Next button sees Enter.
        window.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                Find(forward: false);
            }
            else if (e.Key == Key.F3)
            {
                e.Handled = true;
                Find(forward: !e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            }
        }, RoutingStrategies.Tunnel);
        window.Opened += (_, _) => query.Focus();
        window.Closed += (_, _) =>
        {
            _findInPageWindow = null;
            _updateFindMode = null;
        };
        _findInPageWindow = window;
        window.Show(this);
    }

    private void OnNativeSelectAllClicked(object? sender, EventArgs e)
    {
        if (IsActiveGrid() is { } grid) SelectAllCells(grid);
    }

    private async void OnNativeCopyClicked(object? sender, EventArgs e) =>
        await CopyActiveSelectionAsync();

    private async void OnNativePasteClicked(object? sender, EventArgs e) =>
        await PasteIntoActiveGridAsync();

    private async Task<byte[]?> CopySelectionAsync(TeletextGridControl grid)
    {
        if (grid.Page is not { } page || Clipboard is null) return null;

        int startX = Math.Clamp(grid.SelectedColumn, 0, 39);
        int startY = Math.Clamp(grid.SelectedRow, 0, 24);
        int width = Math.Min(Math.Max(grid.SelectionWidth, 1), 40 - startX);
        int height = Math.Min(Math.Max(grid.SelectionHeight, 1), 25 - startY);
        byte[] block = CreateByteBlock(page, startX, startY, width, height);
        var item = DataTransferItem.Create(TeletextClipboardFormat, block);
        item.SetText(CreatePlainTextBlock(page, startX, startY, width, height));
        var transfer = new DataTransfer();
        transfer.Add(item);
        await Clipboard.SetDataAsync(transfer);
        return block;
    }

    private static string CreatePlainTextBlock(
        TeletextPage page,
        int startX,
        int startY,
        int width,
        int height)
    {
        var text = new StringBuilder(height * (width + Environment.NewLine.Length));
        for (int y = 0; y < height; y++)
        {
            if (y > 0) text.Append(Environment.NewLine);
            for (int x = 0; x < width; x++)
            {
                Cell cell = page.Grid[startX + x, startY + y];
                if (cell.IsMosaic)
                {
                    text.Append(' ');
                }
                else if (!string.IsNullOrEmpty(cell.EnhancementText))
                {
                    text.Append(cell.EnhancementText);
                }
                else
                {
                    text.Append(cell.Character is >= ' ' and not '\x7F'
                        ? cell.Character
                        : ' ');
                }
            }
        }
        return text.ToString();
    }

    private static byte[] CreateByteBlock(
        TeletextPage page,
        int startX,
        int startY,
        int width,
        int height)
    {
        // Binary layout: "T42", version, width, height, then for every selected
        // cell a presence byte followed by the exact captured payload byte.
        var block = new byte[6 + width * height * 2];
        block[0] = (byte)'T';
        block[1] = (byte)'4';
        block[2] = (byte)'2';
        block[3] = 2;
        block[4] = (byte)width;
        block[5] = (byte)height;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                int sourceX = startX + x;
                int sourceY = startY + y;
                int binaryIndex = 6 + index * 2;

                // In row 0, columns 0-7 are page metadata rather than display bytes.
                if (!(sourceY == 0 && sourceX < 8))
                {
                    byte[] raw = page.RawRows[sourceY]
                        ?? CreateBlankPacket(page, sourceY);
                    block[binaryIndex] = 1;
                    block[binaryIndex + 1] = raw[2 + sourceX];
                }
            }
        }

        return block;
    }

    private async Task PasteSelectionAsync()
    {
        if (SquashGrid.Page is null || Clipboard is null) return;

        byte[]? block = await Clipboard.TryGetValueAsync(TeletextClipboardFormat);
        int startX = Math.Clamp(SquashGrid.SelectedColumn, 0, 39);
        int startY = Math.Clamp(SquashGrid.SelectedRow, 0, 24);
        if (block is not null && block.Length >= 6
            && block[0] == (byte)'T' && block[1] == (byte)'4' && block[2] == (byte)'2'
            && block[3] == 2)
        {
            PasteByteBlockIntoSquash(block, startX, startY, updateSquashSelection: true);
            return;
        }

        string? text = await Clipboard.TryGetTextAsync();
        if (!string.IsNullOrEmpty(text))
            PastePlainTextIntoSquash(text, startX, startY);
    }

    private void PastePlainTextIntoSquash(string clipboardText, int startX, int startY)
    {
        if (SquashGrid.Page is not { } page) return;

        string[] lines = clipboardText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        int pasteHeight = Math.Min(lines.Length, 25 - startY);
        int pasteWidth = 0;
        int replacedCharacters = 0;
        bool changed = false;
        bool addedEnhancements = false;
        EnsurePageHistory(page);

        for (int lineIndex = 0; lineIndex < pasteHeight; lineIndex++)
        {
            int column = startX;
            TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(lines[lineIndex]);
            while (column < 40 && elements.MoveNext())
            {
                string element = elements.GetTextElement();
                if (element == "\t") element = " ";
                int row = startY + lineIndex;
                int relativeWidth = column - startX + 1;
                pasteWidth = Math.Max(pasteWidth, relativeWidth);

                if (row == 0 && column < 8)
                {
                    column++;
                    continue;
                }

                bool isDiacritic = false;
                char baseCharacter = default;
                int diacritical = -1;
                byte code;
                if (TryEncodeDisplayedG0Character(page, element, column, row, out code))
                {
                    // Prefer an exact Level-1 national-subset character when the
                    // current page can represent it without an enhancement packet.
                }
                else if (TryGetLevel15Diacritic(
                             element, out baseCharacter, out diacritical))
                {
                    isDiacritic = true;
                    code = (byte)baseCharacter;
                }
                else
                {
                    code = (byte)'?';
                    replacedCharacters++;
                }

                byte[] raw = page.RawRows[row] is { } existing
                    ? (byte[])existing.Clone()
                    : CreateBlankPacket(page, row);
                raw[2 + column] = WithOddParity(code);
                PageAssembler.ApplyRow(page, row, raw);
                changed = true;

                if (isDiacritic)
                {
                    if (TrySetLevel15DiacriticReplacingCorruptPackets(
                            page, column, row, baseCharacter, diacritical, out _))
                    {
                        addedEnhancements = true;
                    }
                    else
                    {
                        replacedCharacters++;
                    }
                }
                column++;
            }
        }

        if (!changed) return;

        PageAssembler.ApplyLevel15Enhancements(page);
        CommitPageEdit(page);
        SquashGrid.SetSelectionSize(Math.Max(pasteWidth, 1), Math.Max(pasteHeight, 1));
        if (addedEnhancements) UpdateEnhancementList(page);
        SquashGrid.InvalidateVisual();
        if (replacedCharacters > 0)
        {
            _ = SquashGrid.ShowSelectionStatusAsync(
                $"{replacedCharacters} unsupported "
                + (replacedCharacters == 1 ? "character" : "characters")
                + " replaced");
        }
    }

    private static bool TryEncodeDisplayedG0Character(
        TeletextPage page,
        string textElement,
        int column,
        int row,
        out byte code)
    {
        code = default;
        if (textElement.Length != 1) return false;

        char character = textElement[0];
        int nationalOption = page.NationalOptionAt(column, row);
        for (int candidate = 0x20; candidate <= 0x7F; candidate++)
        {
            if (CharacterSets.Decode((byte)candidate, nationalOption) != character) continue;
            code = (byte)candidate;
            return true;
        }

        // Preserve the editor's existing direct G0 input behaviour when a national
        // option replaces the visual meaning of an otherwise valid ASCII code.
        if (character is < ' ' or > '\x7F') return false;
        code = (byte)character;
        return true;
    }

    private void PasteByteBlockIntoSquash(
        byte[] block,
        int startX,
        int startY,
        bool updateSquashSelection,
        bool commitEdit = true)
    {
        if (SquashGrid.Page is not { } page || block.Length < 6
            || block[0] != (byte)'T' || block[1] != (byte)'4' || block[2] != (byte)'2'
            || block[3] != 2)
            return;

        int blockWidth = block[4];
        int blockHeight = block[5];
        if (blockWidth <= 0 || blockHeight <= 0
            || block.Length < 6 + blockWidth * blockHeight * 2)
            return;

        startX = Math.Clamp(startX, 0, 39);
        startY = Math.Clamp(startY, 0, 24);
        int pasteWidth = Math.Min(blockWidth, 40 - startX);
        int pasteHeight = Math.Min(blockHeight, 25 - startY);
        EnsurePageHistory(page);

        for (int y = 0; y < pasteHeight; y++)
        {
            int targetY = startY + y;
            byte[] raw = page.RawRows[targetY] is { } existing
                ? (byte[])existing.Clone()
                : CreateBlankPacket(page, targetY);

            for (int x = 0; x < pasteWidth; x++)
            {
                int sourceIndex = y * blockWidth + x;
                int binaryIndex = 6 + sourceIndex * 2;
                int targetX = startX + x;

                // Header columns 0-7 contain page metadata, not display cells, so a
                // rectangular content paste deliberately leaves them untouched.
                if (!(targetY == 0 && targetX < 8)
                    && block[binaryIndex] != 0)
                {
                    raw[2 + targetX] = block[binaryIndex + 1];
                }
            }

            // Decode from the start of the complete target row. Attribute state is
            // therefore determined only by actual control bytes present before/in
            // the pasted block, exactly as it will be when exported and re-opened.
            PageAssembler.ApplyRow(page, targetY, raw);
        }

        if (updateSquashSelection)
            SquashGrid.SetSelectionSize(pasteWidth, pasteHeight);
        if (commitEdit)
            CommitPageEdit(page);
        SquashGrid.InvalidateVisual();
    }

    private static bool TryGetTeletextCharacter(KeyEventArgs e, out char character)
    {
        character = default;
        // Avalonia/Linux does not consistently populate KeySymbol for Space when a
        // Button owns keyboard focus. Recognize it explicitly so the tunnel handler
        // consumes it as editor input before Button can interpret it as another click.
        if (e.Key == Key.Space)
        {
            character = ' ';
            return true;
        }

        // X11 can also omit KeySymbol for shifted number-row punctuation while
        // still reporting the physical key and modifiers correctly.
        if (e.Key == Key.D1 && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            character = '!';
            return true;
        }

        string? symbol = e.KeySymbol;
        if (string.IsNullOrEmpty(symbol) || symbol.Length != 1) return false;

        char candidate = symbol[0];
        if (candidate is < '\x20' or > '\x7F') return false;

        character = candidate;
        return true;
    }

    private static bool IsMosaicModeBeforeCell(TeletextPage page, int column, int row)
    {
        if (column is < 0 or >= 40 || row is < 0 or >= 25
            || page.RawRows[row] is not { Length: 42 } raw)
            return page.Grid[column, row].IsMosaic;

        bool mosaicMode = false;
        int firstColumn = row == 0 ? 8 : 0;
        for (int currentColumn = firstColumn; currentColumn < column; currentColumn++)
        {
            byte code = (byte)(raw[2 + currentColumn] & 0x7F);
            if (code is <= 0x07)
                mosaicMode = false;
            else if (code is >= 0x10 and <= 0x17)
                mosaicMode = true;
        }

        return mosaicMode;
    }

    private static bool IsBlastThroughCharacterAtCell(
        TeletextPage page, int column, int row)
    {
        if (column is < 0 or >= 40 || row is < 0 or >= 25
            || page.RawRows[row] is not { Length: 42 } raw)
            return false;

        byte code = (byte)(raw[2 + column] & 0x7F);
        return code is >= 0x40 and <= 0x5F;
    }

    private static bool IsControlCodeAtCell(
        TeletextPage page, int column, int row)
    {
        if (column is < 0 or >= 40 || row is < 0 or >= 25
            || (row == 0 && column < 8)
            || page.RawRows[row] is not { Length: 42 } raw)
            return false;

        return (raw[2 + column] & 0x7F) <= 0x1F;
    }

    private static bool TryGetLevel15Diacritic(
        KeyEventArgs e,
        out char baseCharacter,
        out int diacritical) =>
        TryGetLevel15Diacritic(e.KeySymbol, out baseCharacter, out diacritical);

    private static bool TryGetLevel15Diacritic(
        string? symbol,
        out char baseCharacter,
        out int diacritical)
    {
        baseCharacter = default;
        diacritical = -1;
        if (string.IsNullOrEmpty(symbol)) return false;

        if (symbol is "Đ" or "đ")
        {
            bool upperCase = symbol == "Đ";
            baseCharacter = upperCase ? 'D' : 'd';
            diacritical = upperCase ? 16 : 17;
            return true;
        }

        string decomposed = symbol.Normalize(NormalizationForm.FormD);
        if (decomposed.Length != 2 || decomposed[0] is < '\x20' or > '\x7F')
            return false;

        diacritical = decomposed[1] switch
        {
            '\u0300' => 1,
            '\u0301' => 2,
            '\u0302' => 3,
            '\u0303' => 4,
            '\u0304' => 5,
            '\u0306' => 6,
            '\u0307' => 7,
            '\u0308' => 8,
            '\u0323' => 9,
            '\u030A' => 10,
            '\u0327' => 11,
            '\u0332' => 12,
            '\u030B' => 13,
            '\u0328' => 14,
            '\u030C' => 15,
            _ => -1,
        };
        if (diacritical < 0) return false;

        baseCharacter = decomposed[0];
        return true;
    }

    private static bool IsEditingKey(KeyEventArgs e) =>
        TryGetTeletextCharacter(e, out _)
        || TryGetLevel15Diacritic(e, out _, out _)
        || e.Key is Key.Back or Key.Delete or Key.Enter;

    private async Task WarnBroadcastReadOnlyAsync()
    {
        bool showExplanation = BroadcastPaneGrid.IsVisible
            && !SquashPaneGrid.IsVisible
            && !_broadcastReadOnlyExplanationShown;
        if (showExplanation)
            _broadcastReadOnlyExplanationShown = true;

        PlaySystemErrorSound();
        await BroadcastGrid.FlashReadOnlyWarningAsync();

        if (!showExplanation) return;
        await ShowMessageAsync(
            "Full broadcast capture is read-only",
            "A full broadcast capture cannot be edited directly.\n\n" +
            "To restore and edit Teletext pages, choose Page > Create squashed stream. " +
            "The squashed stream will open in the editable left pane.");
    }

    private void DeletePreviousCell()
    {
        if (SquashGrid.Page is not { } page) return;

        int x = SquashGrid.SelectedColumn;
        int y = SquashGrid.SelectedRow;
        if (x > 0)
        {
            x--;
        }
        else if (y > 0)
        {
            y--;
            x = 39;
        }
        else
        {
            return;
        }

        if (y == 0 && x < 8)
        {
            SquashGrid.MoveSelectionTo(8, 0);
            return;
        }

        EnsurePageHistory(page);
        byte[] raw = page.RawRows[y] is { } existing
            ? (byte[])existing.Clone()
            : CreateBlankPacket(page, y);
        raw[2 + x] = WithOddParity(0x20);
        PageAssembler.ApplyRow(page, y, raw);
        CommitPageEdit(page);
        SquashGrid.SetSelectionSize(1, 1);
        SquashGrid.MoveSelectionTo(x, y);
        SquashGrid.InvalidateVisual();
    }

    private static void PlaySystemErrorSound()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                MessageBeep(0x00000010); // MB_ICONHAND / system error sound
                return;
            }

            if (OperatingSystem.IsLinux() && File.Exists("/usr/bin/canberra-gtk-play"))
            {
                var sound = new ProcessStartInfo
                {
                    FileName = "/usr/bin/canberra-gtk-play",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                sound.ArgumentList.Add("--id=dialog-error");
                Process.Start(sound);
                return;
            }

            Console.Write('\a');
        }
        catch
        {
            // Visual feedback still works on systems where no desktop bell exists.
        }
    }

    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint type);

    private static byte WithOddParity(byte sevenBitValue)
    {
        byte value = (byte)(sevenBitValue & 0x7F);
        int setBits = 0;
        for (int bit = 0; bit < 7; bit++)
            setBits += (value >> bit) & 1;

        return setBits % 2 == 0 ? (byte)(value | 0x80) : value;
    }

    private TeletextGridControl? IsActiveGrid()
    {
        if (SquashGrid.IsActive) return SquashGrid;
        if (BroadcastGrid.IsActive) return BroadcastGrid;
        return null;
    }

    private void OnSquashGridCellSelected(object? sender, EventArgs e)
    {
        SquashGrid.IsActive = true;
        BroadcastGrid.IsActive = false;
        BroadcastGrid.ClearSelection();
        UpdateNavigationMenuAvailability();
        UpdateCellAwareToolbar();
        UpdateVideoBookmarkUi();
        UpdateG0SubsetMenuChecks();
    }

    private void OnBroadcastGridCellSelected(object? sender, EventArgs e)
    {
        BroadcastGrid.IsActive = true;
        SquashGrid.IsActive = false;
        SquashGrid.ClearSelection();
        UpdateNavigationMenuAvailability();
        UpdateVideoBookmarkUi();
        UpdateG0SubsetMenuChecks();
    }

    private void OnCloneBlockDropRequested(object? sender, CloneBlockDropRequestedEventArgs e)
    {
        if (sender != SquashGrid || SquashGrid.Page is not { } page) return;

        byte[] block = CreateByteBlock(
            page,
            e.SourceColumn,
            e.SourceRow,
            e.Width,
            e.Height);
        PasteByteBlockIntoSquash(
            block,
            e.TargetColumn,
            e.TargetRow,
            updateSquashSelection: true);
    }

    private async void OnDiacriticMoveRequested(object? sender, DiacriticMoveRequestedEventArgs e)
    {
        if (sender != SquashGrid || SquashGrid.Page is not { } page) return;
        EnsurePageHistory(page);

        if (!PageAssembler.TryMoveLevel15Diacritic(
                page,
                e.DesignationCode,
                e.TripletNumber,
                e.TargetColumn,
                e.TargetRow,
                out string error))
        {
            PlaySystemErrorSound();
            await ShowEnhancementErrorAsync("Cannot move diacritic", error, page);
            return;
        }

        CommitPageEdit(page);
        UpdateEnhancementList(page);
        SquashGrid.InvalidateVisual();
    }

    private void OnDiacriticDeleteRequested(object? sender, DiacriticDeleteRequestedEventArgs e)
    {
        if (sender != SquashGrid || SquashGrid.Page is not { } page) return;
        var packet = page.EnhancementPackets.FirstOrDefault(
            candidate => candidate.DesignationCode == e.DesignationCode
                && candidate.Triplets.Any(triplet => triplet.TripletNumber == e.TripletNumber));
        if (packet is null) return;

        EnsurePageHistory(page);
        if (!PageAssembler.DeleteEnhancementTriplet(page, packet, e.TripletNumber)) return;

        CommitPageEdit(page);
        UpdateEnhancementList(page);
        SquashGrid.InvalidateVisual();
    }

    private void InitializeTransferButtons()
    {
        if (TransferButtonsGrid == null) return;

        for (int i = 0; i < 25; i++)
        {
            var btn = new Button
            {
                Content = "◀︎",
                Width = 32,
                Height = 23,
                FontSize = 12,
                FontFamily = new FontFamily("Menlo,DejaVu Sans Mono,monospace"),
                Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Tag = i,
                Margin = new Thickness(0, 0, 0, 1)
            };
            btn.Click += OnTransferRowClicked;
            btn.AddHandler(
                InputElement.PointerPressedEvent,
                OnTransferRowPointerPressed,
                RoutingStrategies.Tunnel,
                handledEventsToo: true);
            btn.PointerEntered += OnTransferRowPointerEntered;
            btn.PointerExited += OnTransferRowPointerExited;
            TransferButtonsGrid.Children.Add(btn);
        }
    }

    private void InitializeFastextToolbars()
    {
        BuildFastextToolbar(
            SquashFastextGrid,
            editable: true,
            _squashFastextPageFields,
            _squashFastextSubpageFields);
        BuildFastextToolbar(
            BroadcastFastextGrid,
            editable: false,
            _broadcastFastextPageFields,
            _broadcastFastextSubpageFields);
        UpdateFastextToolbars();
    }

    private void BuildFastextToolbar(
        Panel container,
        bool editable,
        TextBox[] pageFields,
        TextBox[] subpageFields)
    {
        string[] labels = ["Red", "Green", "Yellow", "Cyan", "Index", "Next"];
        string[] colours = ["#E51C23", "#16C43B", "#F2DF16", "#19C7D4", "#E2E2E2", "#BDBDBD"];
        container.Children.Clear();
        for (int linkIndex = 0; linkIndex < 6; linkIndex++)
        {
            var pageField = CreateFastextField(linkIndex, isSubpage: false, editable, colours[linkIndex]);
            var subpageField = CreateFastextField(linkIndex, isSubpage: true, editable, colours[linkIndex]);
            pageFields[linkIndex] = pageField;
            subpageFields[linkIndex] = subpageField;
            ToolTip.SetTip(pageField, $"{labels[linkIndex]} target page");
            ToolTip.SetTip(subpageField, $"{labels[linkIndex]} target subpage");
            var divider = new Border
            {
                BorderBrush = new SolidColorBrush(Color.Parse("#777777")),
                BorderThickness = new Thickness(1, 0, 0, 0),
            };
            Grid.SetColumn(divider, 1);
            Grid.SetColumn(subpageField, 2);
            var targetGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("31,1,40"),
            };
            targetGrid.Children.Add(pageField);
            targetGrid.Children.Add(divider);
            targetGrid.Children.Add(subpageField);
            container.Children.Add(new Border
            {
                Margin = new Thickness(1, 0),
                BorderBrush = new SolidColorBrush(Color.Parse("#777777")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                ClipToBounds = true,
                Child = targetGrid,
            });
        }
    }

    private TextBox CreateFastextField(
        int linkIndex,
        bool isSubpage,
        bool editable,
        string colour)
    {
        var background = new SolidColorBrush(Color.Parse(colour));
        var field = new TextBox
        {
            Tag = new FastextFieldTag(linkIndex, isSubpage),
            Height = 24,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            Background = background,
            Foreground = Brushes.Black,
            SelectionBrush = new SolidColorBrush(Color.Parse("#80FFFFFF")),
            SelectionForegroundBrush = Brushes.Black,
            CaretBrush = Brushes.Black,
            BorderThickness = new Thickness(0),
            FontFamily = new FontFamily("Menlo,DejaVu Sans Mono,monospace"),
            FontSize = 10,
            FontWeight = FontWeight.Bold,
            TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsReadOnly = !editable,
            Focusable = editable,
        };
        // Fluent's dark theme replaces a TextBox background while it has focus.
        // Keep every Fastext half in its link colour through all interaction states.
        field.Resources["TextControlBackground"] = background;
        field.Resources["TextControlBackgroundPointerOver"] = background;
        field.Resources["TextControlBackgroundFocused"] = background;
        field.Resources["TextControlBackgroundDisabled"] = background;
        field.Resources["TextControlForeground"] = Brushes.Black;
        field.Resources["TextControlForegroundPointerOver"] = Brushes.Black;
        field.Resources["TextControlForegroundFocused"] = Brushes.Black;
        field.Resources["TextControlForegroundDisabled"] = Brushes.Black;
        field.Resources["TextControlBorderBrush"] = Brushes.Transparent;
        field.Resources["TextControlBorderBrushPointerOver"] = Brushes.Transparent;
        field.Resources["TextControlBorderBrushFocused"] = Brushes.Transparent;
        field.Resources["TextControlBorderBrushDisabled"] = Brushes.Transparent;
        field.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        field.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        if (editable)
            field.LostFocus += OnSquashFastextFieldLostFocus;
        return field;
    }

    private void OnSquashFastextFieldLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_updatingFastextUi
            || sender is not TextBox { Tag: FastextFieldTag tag }
            || SquashGrid.Page is not { } page)
            return;

        FastextLink? existing = page.FastextLinks.ElementAtOrDefault(tag.LinkIndex);
        int targetPage = existing is { IsValid: true }
            ? existing.PageNumber
            : (page.Magazine << 8) | page.PageNumber;
        int targetSubpage = existing is { IsValid: true } ? existing.SubPage : 0;

        string pageText = _squashFastextPageFields[tag.LinkIndex].Text?.Trim() ?? string.Empty;
        string subpageText = _squashFastextSubpageFields[tag.LinkIndex].Text?.Trim() ?? string.Empty;
        if (!IsEmptyFastextPlaceholder(pageText)
            && !TryParseFastextPage(pageText, out targetPage))
        {
            UpdateFastextToolbar(page, _squashFastextPageFields, _squashFastextSubpageFields);
            return;
        }
        if (!IsEmptyFastextPlaceholder(subpageText)
            && !subpageText.Equals("ANY", StringComparison.OrdinalIgnoreCase)
            && (!int.TryParse(subpageText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out targetSubpage)
                || (targetSubpage & ~0x3F7F) != 0))
        {
            UpdateFastextToolbar(page, _squashFastextPageFields, _squashFastextSubpageFields);
            return;
        }
        if (subpageText.Equals("ANY", StringComparison.OrdinalIgnoreCase))
            targetSubpage = 0x3F7F;

        EnsurePageHistory(page);
        PageAssembler.SetFastextLink(page, tag.LinkIndex, targetPage, targetSubpage);
        CommitPageEdit(page);
        UpdateFastextToolbars();
    }

    private void OnBroadcastPageCrcPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(BroadcastPageCrcBorder).Properties.IsLeftButtonPressed
            || BroadcastGrid.Page is not { } sourcePage
            || TeletextPageCrc.ReadTransmitted(sourcePage) is not { } crc
            || SquashGrid.Page is not { } page)
            return;

        e.Handled = true;
        if (TeletextPageCrc.ReadTransmitted(page) == crc) return;
        EnsurePageHistory(page);
        PageAssembler.SetPageCrc(page, crc);
        CommitPageEdit(page);
        UpdateFastextToolbars();
    }

    private static bool IsEmptyFastextPlaceholder(string text) =>
        string.IsNullOrWhiteSpace(text) || text.All(character => character == '-');

    private static bool TryParseFastextPage(string text, out int pageNumber)
    {
        pageNumber = 0;
        return text.Length == 3
            && int.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out pageNumber)
            && (pageNumber >> 8) is >= 1 and <= 8;
    }

    private void UpdateFastextToolbars()
    {
        UpdateFastextToolbar(
            SquashGrid.Page,
            _squashFastextPageFields,
            _squashFastextSubpageFields);
        UpdateFastextToolbar(
            BroadcastGrid.Page,
            _broadcastFastextPageFields,
            _broadcastFastextSubpageFields);
        UpdatePageCrcDisplays();
    }

    private void UpdatePageCrcDisplays()
    {
        UpdatePageCrcDisplay(
            SquashGrid.Page,
            SquashPageCrcText,
            SquashCalculatedCrcText,
            SquashCalculatedCrcBorder);
        UpdatePageCrcDisplay(
            BroadcastGrid.Page,
            BroadcastPageCrcText,
            BroadcastCalculatedCrcText,
            BroadcastCalculatedCrcBorder);
        TryUnlockTerminatorAboutFromCrc();
    }

    private void TryUnlockTerminatorAboutFromCrc()
    {
        if (!_reeseEasterEggTriggered
            || SquashGrid.Page is not { } squashPage
            || BroadcastGrid.Page is not { } terminatorPage)
            return;

        if (TeletextPageCrc.Calculate(squashPage) == TeletextPageCrc.Calculate(terminatorPage))
            App.TerminatorAboutUnlocked = true;
    }

    private static void UpdatePageCrcDisplay(
        TeletextPage? page,
        TextBlock transmittedText,
        TextBlock calculatedText,
        Border calculatedBorder)
    {
        if (page is null)
        {
            transmittedText.Text = "----";
            calculatedText.Text = "----";
            calculatedBorder.Background = new SolidColorBrush(Color.Parse("#505054"));
            return;
        }

        ushort calculated = TeletextPageCrc.Calculate(page);
        ushort? transmitted = TeletextPageCrc.ReadTransmitted(page);
        transmittedText.Text = transmitted?.ToString("X4", CultureInfo.InvariantCulture) ?? "----";
        calculatedText.Text = calculated.ToString("X4", CultureInfo.InvariantCulture);
        calculatedBorder.Background = new SolidColorBrush(Color.Parse(
            transmitted is null ? "#505054" : transmitted.Value == calculated ? "#247A38" : "#A52B32"));
        ToolTip.SetTip(calculatedBorder, transmitted is null
            ? "No page CRC is present in packet X/27/0"
            : transmitted.Value == calculated
                ? "Calculated CRC matches the page CRC"
                : "Calculated CRC does not match the page CRC");
    }

    private void UpdateFastextToolbar(
        TeletextPage? page,
        TextBox[] pageFields,
        TextBox[] subpageFields)
    {
        _updatingFastextUi = true;
        try
        {
            for (int linkIndex = 0; linkIndex < 6; linkIndex++)
            {
                FastextLink? link = page?.FastextLinks.ElementAtOrDefault(linkIndex);
                bool valid = link is { IsValid: true };
                pageFields[linkIndex].Text = valid ? link!.PageNumber.ToString("X3") : "---";
                subpageFields[linkIndex].Text = valid
                    ? link!.SubPage == 0x3F7F ? "ANY" : link.SubPage.ToString("X4")
                    : "----";
                pageFields[linkIndex].Opacity = valid ? 1 : 0.62;
                subpageFields[linkIndex].Opacity = valid ? 1 : 0.62;
            }
        }
        finally
        {
            _updatingFastextUi = false;
        }
    }

    private void OnTransferRowPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Button { Tag: int row }) return;
        SquashGrid.SetTransferRowHighlight(row);
        BroadcastGrid.SetTransferRowHighlight(row);
    }

    private void OnTransferRowPointerExited(object? sender, PointerEventArgs e)
    {
        SetTransferRowHighlight(-1);
    }

    private void OnTransferRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Button { Tag: int row }
            || !e.KeyModifiers.HasFlag(KeyModifiers.Shift)
            || !e.GetCurrentPoint((Button)sender).Properties.IsLeftButtonPressed)
            return;

        _pinnedTransferRowHighlight = _pinnedTransferRowHighlight == row ? -1 : row;
        _suppressNextTransferRowClick = true;
        SetPinnedTransferRowHighlight(_pinnedTransferRowHighlight);
    }

    private void SetTransferRowHighlight(int row)
    {
        SquashGrid.SetTransferRowHighlight(row);
        BroadcastGrid.SetTransferRowHighlight(row);
    }

    private void SetPinnedTransferRowHighlight(int row)
    {
        SquashGrid.SetPinnedTransferRowHighlight(row);
        BroadcastGrid.SetPinnedTransferRowHighlight(row);
    }

    /// <summary>
    /// Opens the About window as a modal dialog tied to the main window.
    /// </summary>
    private void AboutButton_Click(object? sender, RoutedEventArgs e)
    {
        TryUnlockTerminatorAboutFromCrc();
        var aboutWindow = new AboutWindow();
        App.ApplyUiScale(aboutWindow);
        aboutWindow.ShowDialog(this);
    }

    private void OnX26EnhancementsSidebarClicked(object? sender, RoutedEventArgs e)
    {
        bool isVisible = X26EnhancementsMenuItem.IsChecked;
        SetX26EnhancementsSidebarVisibility(isVisible, resizeWindow: true);
        _sessionState.ShowX26EnhancementsSidebar = isVisible;
        SaveSessionState();
    }

    private void OnNativeX26EnhancementsSidebarClicked(object? sender, EventArgs e)
    {
        // The macOS native menu exporter updates IsChecked at a different point in
        // the click cycle than the managed Menu control. Toggle from the actual
        // saved preference so hiding the entire left pane does not change it.
        bool isVisible = !_showX26EnhancementsSidebar;
        SetX26EnhancementsSidebarVisibility(isVisible, resizeWindow: true);
        _sessionState.ShowX26EnhancementsSidebar = isVisible;
        SaveSessionState();
    }

    private void OnSuppressFlashClicked(object? sender, RoutedEventArgs e)
    {
        SetSuppressFlash(SuppressFlashMenuItem.IsChecked);
    }

    private void OnNativeSuppressFlashClicked(object? sender, EventArgs e)
    {
        bool suppress = !SquashGrid.SuppressFlash;
        SetSuppressFlash(suppress);

        // Cocoa updates the exported checkbox at a different point in the native
        // click cycle. Re-assert the model value after that cycle has completed.
        Dispatcher.UIThread.Post(() =>
        {
            if (_nativeSuppressFlashMenuItem is not null)
                _nativeSuppressFlashMenuItem.IsChecked = suppress;
        }, DispatcherPriority.Background);
    }

    private void SetSuppressFlash(bool suppress)
    {
        SquashGrid.SuppressFlash = suppress;
        BroadcastGrid.SuppressFlash = suppress;
        SuppressFlashMenuItem.IsChecked = suppress;
        if (_nativeSuppressFlashMenuItem is not null)
            _nativeSuppressFlashMenuItem.IsChecked = suppress;
        _sessionState.SuppressFlash = suppress;
        SaveSessionState();
    }

    private void OnRevealConcealedClicked(object? sender, RoutedEventArgs e)
    {
        SetRevealConcealed(RevealConcealedMenuItem.IsChecked);
    }

    private void OnNativeRevealConcealedClicked(object? sender, EventArgs e)
    {
        bool reveal = !SquashGrid.RevealConcealed;
        SetRevealConcealed(reveal);

        // Same Cocoa checkbox timing workaround as Suppress flash.
        Dispatcher.UIThread.Post(() =>
        {
            if (_nativeRevealConcealedMenuItem is not null)
                _nativeRevealConcealedMenuItem.IsChecked = reveal;
        }, DispatcherPriority.Background);
    }

    private void SetRevealConcealed(bool reveal)
    {
        SquashGrid.RevealConcealed = reveal;
        BroadcastGrid.RevealConcealed = reveal;
        RevealConcealedMenuItem.IsChecked = reveal;
        if (_nativeRevealConcealedMenuItem is not null)
            _nativeRevealConcealedMenuItem.IsChecked = reveal;
        _sessionState.RevealConcealed = reveal;
        SaveSessionState();
    }

    private void OnToolbarOnBottomClicked(object? sender, RoutedEventArgs e) =>
        SetToolbarOnBottom(ToolbarOnBottomMenuItem.IsChecked, saveSession: true);

    private void OnFastextCrcToolbarClicked(object? sender, RoutedEventArgs e) =>
        SetFastextCrcToolbarVisibility(FastextCrcToolbarMenuItem.IsChecked, saveSession: true);

    private void OnNativeFastextCrcToolbarClicked(object? sender, EventArgs e)
    {
        bool isVisible = !(_sessionState.ShowFastextCrcToolbar ?? true);
        SetFastextCrcToolbarVisibility(isVisible, saveSession: true);

        Dispatcher.UIThread.Post(() =>
        {
            if (_nativeFastextCrcToolbarMenuItem is not null)
                _nativeFastextCrcToolbarMenuItem.IsChecked = isVisible;
        }, DispatcherPriority.Background);
    }

    private void SetFastextCrcToolbarVisibility(bool isVisible, bool saveSession)
    {
        SquashFastextToolbar.IsVisible = isVisible;
        BroadcastFastextToolbar.IsVisible = isVisible;
        FastextCrcToolbarMenuItem.IsChecked = isVisible;
        if (_nativeFastextCrcToolbarMenuItem is not null)
            _nativeFastextCrcToolbarMenuItem.IsChecked = isVisible;

        _sessionState.ShowFastextCrcToolbar = isVisible;
        if (saveSession)
            SaveSessionState();

        FitWindowToContent();
    }

    private void OnNativeToolbarOnBottomClicked(object? sender, EventArgs e)
    {
        bool onBottom = !(_sessionState.ToolbarOnBottom ?? false);
        SetToolbarOnBottom(onBottom, saveSession: true);

        Dispatcher.UIThread.Post(() =>
        {
            if (_nativeToolbarOnBottomMenuItem is not null)
                _nativeToolbarOnBottomMenuItem.IsChecked = onBottom;
        }, DispatcherPriority.Background);
    }

    private void SetToolbarOnBottom(bool onBottom, bool saveSession)
    {
        Grid.SetRow(SquashToolbarsStack, onBottom ? 3 : 1);
        Grid.SetRow(SquashContentGrid, onBottom ? 1 : 2);
        Grid.SetRow(SquashFastextToolbar, onBottom ? 2 : 3);
        Grid.SetRow(BroadcastToolbarsStack, onBottom ? 3 : 1);
        Grid.SetRow(BroadcastContentGrid, onBottom ? 1 : 2);
        Grid.SetRow(BroadcastFastextToolbar, onBottom ? 2 : 3);

        ToolbarOnBottomMenuItem.IsChecked = onBottom;
        if (_nativeToolbarOnBottomMenuItem is not null)
            _nativeToolbarOnBottomMenuItem.IsChecked = onBottom;

        _sessionState.ToolbarOnBottom = onBottom;
        UpdateHeaderNavigationVisibility();
        if (saveSession)
            SaveSessionState();

        FitWindowToContent();
    }

    private void OnNativeOpenSquashedClicked(object? sender, EventArgs e) =>
        OnOpenSquashedClicked(sender, new RoutedEventArgs());

    private void OnNativeOpenClicked(object? sender, EventArgs e) =>
        OnOpenClicked(sender, new RoutedEventArgs());

    private void OnNativeOpenVbiCaptureClicked(object? sender, EventArgs e) =>
        OnOpenVbiCaptureClicked(sender, new RoutedEventArgs());

    private void OnNativeImportDvbTeletextClicked(object? sender, EventArgs e) =>
        OnImportDvbTeletextClicked(sender, new RoutedEventArgs());

    private void OnNativeOpenLiveVbiCaptureClicked(object? sender, EventArgs e) =>
        OnOpenLiveVbiCaptureClicked(sender, new RoutedEventArgs());

    private void OnNativeSaveClicked(object? sender, EventArgs e) =>
        OnSaveClicked(sender, new RoutedEventArgs());

    private void OnNativeSaveAsClicked(object? sender, EventArgs e) =>
        OnSaveAsClicked(sender, new RoutedEventArgs());

    private void OnNativeSaveCapturedStreamClicked(object? sender, EventArgs e) =>
        OnSaveCapturedStreamClicked(sender, new RoutedEventArgs());

    private void OnNativeCloseSquashedPageClicked(object? sender, EventArgs e) =>
        OnCloseSquashedPageClicked(sender, new RoutedEventArgs());

    private void OnNativeCloseFullBroadcastClicked(object? sender, EventArgs e) =>
        OnCloseFullBroadcastClicked(sender, new RoutedEventArgs());

    private void OnNativeExportScreenshotClicked(object? sender, EventArgs e) =>
        OnExportScreenshotClicked(sender, new RoutedEventArgs());

    private void OnNativeExportCurrentPageT42Clicked(object? sender, EventArgs e) =>
        OnExportCurrentPageT42Clicked(sender, new RoutedEventArgs());

    private void OnNativeBatchExportScreenshotsClicked(object? sender, EventArgs e) =>
        OnBatchExportScreenshotsClicked(sender, new RoutedEventArgs());

    private void OnNativeExportVideoClicked(object? sender, EventArgs e) =>
        OnExportVideoClicked(sender, new RoutedEventArgs());

    private void OnNativeExitClicked(object? sender, EventArgs e) =>
        OnExitClicked(sender, new RoutedEventArgs());

    private void OnNativeUndoClicked(object? sender, EventArgs e) =>
        OnUndoClicked(sender, new RoutedEventArgs());

    private void OnNativeRedoClicked(object? sender, EventArgs e) =>
        OnRedoClicked(sender, new RoutedEventArgs());

    private void OnNativeInsertControlCodeClicked(object? sender, EventArgs e)
    {
        if (sender is NativeMenuItem item
            && int.TryParse(item.CommandParameter?.ToString(), out int code)
            && code is >= 0 and <= 0x1F)
            InsertControlCodeAtSelection((byte)code);
    }

    private void OnNativeNewPageClicked(object? sender, EventArgs e) =>
        OnNewPageClicked(sender, new RoutedEventArgs());

    private void OnNativeDeletePageClicked(object? sender, EventArgs e) =>
        OnDeletePageClicked(sender, new RoutedEventArgs());

    private void OnNativeCreateSquashedStreamClicked(object? sender, EventArgs e) =>
        OnCreateSquashedStreamClicked(sender, new RoutedEventArgs());

    private void OnNativeApplySquashedRepairsClicked(object? sender, EventArgs e) =>
        OnApplySquashedRepairsClicked(sender, new RoutedEventArgs());

    private void OnNativeG0SubsetClicked(object? sender, EventArgs e)
    {
        if (sender is NativeMenuItem item)
            ApplyG0SubsetSelection(item.CommandParameter?.ToString());
        Dispatcher.UIThread.Post(UpdateG0SubsetMenuChecks, DispatcherPriority.Background);
    }

    private void OnG0SubsetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item)
            ApplyG0SubsetSelection(item.CommandParameter?.ToString());
    }

    private void OnNativeSecondaryG0SubsetClicked(object? sender, EventArgs e)
    {
        if (sender is NativeMenuItem item) ApplyG0SubsetSelection(item.CommandParameter?.ToString(), secondary: true);
        Dispatcher.UIThread.Post(UpdateG0SubsetMenuChecks, DispatcherPriority.Background);
    }

    private void OnSecondaryG0SubsetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item) ApplyG0SubsetSelection(item.CommandParameter?.ToString(), secondary: true);
    }

    private void ApplyG0SubsetSelection(string? selection, bool secondary = false)
    {
        int? selectedSubset;
        if (string.Equals(selection, "auto", StringComparison.OrdinalIgnoreCase))
            selectedSubset = null;
        else if (string.Equals(selection, "default", StringComparison.OrdinalIgnoreCase))
            selectedSubset = -1;
        else if (secondary && selection == "none")
            selectedSubset = -2;
        else if (int.TryParse(selection, out int option) && CharacterSets.IsNationalSubset(option))
            selectedSubset = option;
        else
            return;

        if (secondary)
            _fileSecondaryG0Subset = selectedSubset;
        else
            _fileG0Subset = selectedSubset;

        if (BroadcastGrid.Page is { } broadcastPage) ApplyFileG0SubsetToPage(broadcastPage);
        if (SquashGrid.Page is { } squashPage) ApplyFileG0SubsetToPage(squashPage);
        BroadcastGrid.InvalidateVisual();
        SquashGrid.InvalidateVisual();
        UpdateEnhancementList(SquashGrid.Page);
        UpdateG0SubsetMenuChecks();
    }

    private void ApplyFileG0SubsetToPage(TeletextPage page)
    {
        int? selectedSubset = _fileG0Subset;
        int? secondary = _fileSecondaryG0Subset;
        if (page.NationalOptionOverride == selectedSubset && page.SecondaryNationalOptionOverride == secondary) return;
        page.SecondaryNationalOptionOverride = secondary;
        PageAssembler.SetNationalOptionOverride(page, selectedSubset);
    }

    private void UpdateG0SubsetMenuChecks()
    {
        int? selectedSubset = _fileG0Subset;

        foreach (MenuItem item in G0SubsetMenuItem.Items.OfType<MenuItem>())
            item.IsChecked = IsG0MenuSelectionChecked(item.CommandParameter?.ToString(), selectedSubset);

        if (_nativeG0SubsetMenuItem?.Menu is { } nativeMenu)
        {
            foreach (NativeMenuItem item in nativeMenu.Items.OfType<NativeMenuItem>())
                item.IsChecked = IsG0MenuSelectionChecked(item.CommandParameter?.ToString(), selectedSubset);
        }
        int? secondary = _fileSecondaryG0Subset;
        foreach (MenuItem item in SecondaryG0SubsetMenuItem.Items.OfType<MenuItem>())
            item.IsChecked = IsG0MenuSelectionChecked(item.CommandParameter?.ToString(), secondary);
        if (_nativeSecondaryG0SubsetMenuItem?.Menu is { } secondaryMenu)
            foreach (NativeMenuItem item in secondaryMenu.Items.OfType<NativeMenuItem>())
                item.IsChecked = IsG0MenuSelectionChecked(item.CommandParameter?.ToString(), secondary);
    }

    private static bool IsG0MenuSelectionChecked(string? selection, int? selectedSubset)
    {
        if (string.Equals(selection, "auto", StringComparison.OrdinalIgnoreCase))
            return !selectedSubset.HasValue;
        if (string.Equals(selection, "default", StringComparison.OrdinalIgnoreCase))
            return selectedSubset == -1;
        if (selection == "none") return selectedSubset == -2;
        return int.TryParse(selection, out int option)
            && CharacterSets.IsNationalSubset(option)
            && selectedSubset == option;
    }

    private void OnNativeChooseFontClicked(object? sender, EventArgs e) =>
        OnChooseFontClicked(sender, new RoutedEventArgs());

    private void OnNativePreferencesClicked(object? sender, EventArgs e) =>
        OnPreferencesClicked(sender, new RoutedEventArgs());

    private void OnDisableLiveVbiVideoPreviewClicked(object? sender, RoutedEventArgs e) =>
        SetDisableLiveVbiVideoPreview(DisableLiveVbiVideoPreviewMenuItem.IsChecked, saveSession: true);

    private void OnNativeDisableLiveVbiVideoPreviewClicked(object? sender, EventArgs e)
    {
        // Cocoa updates the exported checkbox at a different point in the click
        // cycle, so toggle from the saved model value.
        bool disabled = !(_sessionState.DisableLiveVbiVideoPreview ?? false);
        SetDisableLiveVbiVideoPreview(disabled, saveSession: true);
        Dispatcher.UIThread.Post(() =>
        {
            if (_nativeDisableLiveVbiVideoPreviewMenuItem is not null)
                _nativeDisableLiveVbiVideoPreviewMenuItem.IsChecked = disabled;
        }, DispatcherPriority.Background);
    }

    private void SetDisableLiveVbiVideoPreview(bool disabled, bool saveSession)
    {
        DisableLiveVbiVideoPreviewMenuItem.IsChecked = disabled;
        if (_nativeDisableLiveVbiVideoPreviewMenuItem is not null)
            _nativeDisableLiveVbiVideoPreviewMenuItem.IsChecked = disabled;
        _sessionState.DisableLiveVbiVideoPreview = disabled;
        if (saveSession)
            SaveSessionState();
    }

    private void OnLinkPaneNavigationClicked(object? sender, RoutedEventArgs e) =>
        SetLinkPaneNavigation(LinkPaneNavigationMenuItem.IsChecked, saveSession: true);

    private void OnNativeLinkPaneNavigationClicked(object? sender, EventArgs e)
    {
        bool linked = !(_sessionState.LinkPaneNavigation ?? false);
        SetLinkPaneNavigation(linked, saveSession: true);
        Dispatcher.UIThread.Post(() =>
        {
            if (_nativeLinkPaneNavigationMenuItem is not null)
                _nativeLinkPaneNavigationMenuItem.IsChecked = linked;
        }, DispatcherPriority.Background);
    }

    private void SetLinkPaneNavigation(bool linked, bool saveSession)
    {
        LinkPaneNavigationMenuItem.IsChecked = linked;
        if (_nativeLinkPaneNavigationMenuItem is not null)
            _nativeLinkPaneNavigationMenuItem.IsChecked = linked;
        _sessionState.LinkPaneNavigation = linked;
        if (saveSession)
            SaveSessionState();
    }

    private void OnLinkDoubleHeightCellsClicked(object? sender, RoutedEventArgs e) =>
        SetLinkDoubleHeightCells(LinkDoubleHeightCellsMenuItem.IsChecked, saveSession: true);

    private void OnNativeLinkDoubleHeightCellsClicked(object? sender, EventArgs e)
    {
        bool linked = !(_sessionState.LinkDoubleHeightCells ?? true);
        SetLinkDoubleHeightCells(linked, saveSession: true);
        Dispatcher.UIThread.Post(() =>
        {
            if (_nativeLinkDoubleHeightCellsMenuItem is not null)
                _nativeLinkDoubleHeightCellsMenuItem.IsChecked = linked;
        }, DispatcherPriority.Background);
    }

    private void SetLinkDoubleHeightCells(bool linked, bool saveSession)
    {
        LinkDoubleHeightCellsMenuItem.IsChecked = linked;
        if (_nativeLinkDoubleHeightCellsMenuItem is not null)
            _nativeLinkDoubleHeightCellsMenuItem.IsChecked = linked;
        SquashGrid.LinkDoubleHeightCells = linked;
        _sessionState.LinkDoubleHeightCells = linked;
        if (saveSession)
            SaveSessionState();
    }

    private void OnNativeCaptureCardPresetsClicked(object? sender, EventArgs e) =>
        OnCaptureCardPresetsClicked(sender, new RoutedEventArgs());

    private void SetX26EnhancementsSidebarVisibility(bool isVisible, bool resizeWindow)
    {
        _showX26EnhancementsSidebar = isVisible;
        ApplyX26EnhancementsSidebarVisibility(resizeWindow);
    }

    private void ApplyX26EnhancementsSidebarVisibility(bool resizeWindow)
    {
        bool squashVisible = SquashPaneGrid.IsVisible;
        bool broadcastVisible = BroadcastPaneGrid.IsVisible;
        bool dualView = squashVisible && broadcastVisible;
        bool leftOnlyView = squashVisible && !broadcastVisible;
        bool isVisible = leftOnlyView || (dualView && _showX26EnhancementsSidebar);

        X26EnhancementsMenuItem.IsEnabled = dualView;
        X26EnhancementsMenuItem.IsChecked = leftOnlyView ||
                                            (dualView && _showX26EnhancementsSidebar);
        if (_nativeX26EnhancementsMenuItem is not null)
        {
            _nativeX26EnhancementsMenuItem.IsEnabled = dualView;
            _nativeX26EnhancementsMenuItem.IsChecked = X26EnhancementsMenuItem.IsChecked;
        }

        X26SidebarSection.IsVisible = isVisible;
        UpdateLeftSidebarSectionLayout();
        SquashContentGrid.InvalidateMeasure();
        MainGrid.InvalidateMeasure();

        if (resizeWindow || !IsVisible)
            FitWindowToContent();
    }

    private void OnVideoBookmarksSidebarClicked(object? sender, RoutedEventArgs e) =>
        SetVideoBookmarksSidebarVisibility(VideoBookmarksMenuItem.IsChecked, resizeWindow: true);

    private void OnNativeVideoBookmarksSidebarClicked(object? sender, EventArgs e)
    {
        bool show = !_showVideoBookmarks;
        SetVideoBookmarksSidebarVisibility(show, resizeWindow: true);
        Dispatcher.UIThread.Post(() =>
        {
            if (_nativeVideoBookmarksMenuItem is not null)
                _nativeVideoBookmarksMenuItem.IsChecked = show;
        }, DispatcherPriority.Background);
    }

    private void SetVideoBookmarksSidebarVisibility(bool show, bool resizeWindow)
    {
        _showVideoBookmarks = show;
        _sessionState.ShowVideoBookmarks = show;
        ApplyVideoBookmarkSidebarVisibility(resizeWindow);
        SaveSessionState();
    }

    private void ApplyVideoBookmarkSidebarVisibility(bool resizeWindow)
    {
        bool squashVisible = SquashPaneGrid.IsVisible;
        bool broadcastVisible = BroadcastPaneGrid.IsVisible;
        bool dualView = squashVisible && broadcastVisible;
        bool leftBookmarksVisible = squashVisible && (!dualView || _showVideoBookmarks);

        VideoBookmarksMenuItem.IsEnabled = dualView;
        VideoBookmarksMenuItem.IsChecked = leftBookmarksVisible;
        if (_nativeVideoBookmarksMenuItem is not null)
        {
            _nativeVideoBookmarksMenuItem.IsEnabled = dualView;
            _nativeVideoBookmarksMenuItem.IsChecked = leftBookmarksVisible;
        }
        VideoBookmarkSidebarSection.IsVisible = leftBookmarksVisible;
        UpdateLeftSidebarSectionLayout();
        if (resizeWindow || !IsVisible) FitWindowToContent();
    }

    private void UpdateLeftSidebarSectionLayout()
    {
        bool showX26 = X26SidebarSection.IsVisible;
        bool showBookmarks = VideoBookmarkSidebarSection.IsVisible;
        SidebarSectionsGrid.RowDefinitions[0].Height = showX26
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
        SidebarSectionsGrid.RowDefinitions[1].Height = showBookmarks
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
        SidebarSectionsGrid.RowSpacing = showX26 && showBookmarks ? 8 : 0;
        EnhancementSidebar.IsVisible = showX26 || showBookmarks;
        double paneWidth = EnhancementSidebar.IsVisible
            ? 936 // 280 sidebar + 6 gap + 650 teletext panel
            : 650;
        SquashHeaderGrid.Width = paneWidth;
        SquashFooterGrid.Width = paneWidth;
        SquashFilePathText.MaxWidth = (paneWidth - SquashFooterGrid.ColumnSpacing) / 2;
        SquashContentGrid.InvalidateMeasure();
        MainGrid.InvalidateMeasure();
    }

    private void OnVideoBookmarkTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updatingVideoBookmarkText) return;
        TeletextPage? page = SquashGrid.Page;
        string? path = _squashFilePath;
        if (page is null || string.IsNullOrWhiteSpace(path)) return;

        RecentFileEntry? file = _sessionState.RecentFiles.FirstOrDefault(entry =>
            string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase));
        if (file is null) return;
        file.VideoBookmarks ??= new List<VideoBookmarkEntry>();
        VideoBookmarkEntry? bookmark = file.VideoBookmarks.FirstOrDefault(item =>
            item.Magazine == page.Magazine && item.Page == page.PageNumber && item.Subpage == page.SubPage);
        string name = VideoBookmarkTextBox.Text?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            if (bookmark is not null) file.VideoBookmarks.Remove(bookmark);
        }
        else if (bookmark is null)
        {
            file.VideoBookmarks.Add(new VideoBookmarkEntry
            {
                Magazine = page.Magazine,
                Page = page.PageNumber,
                Subpage = page.SubPage,
                Name = name,
            });
        }
        else
        {
            bookmark.Name = name;
        }
        SaveSessionState();
        UpdateVideoBookmarkLists();
    }

    private void UpdateVideoBookmarkUi()
    {
        _updatingVideoBookmarkText = true;
        VideoBookmarkTextBox.Text = GetVideoBookmarkName(_squashFilePath, SquashGrid.Page);
        _updatingVideoBookmarkText = false;
        UpdateVideoBookmarkLists();
    }

    private string GetVideoBookmarkName(string? path, TeletextPage? page)
    {
        if (string.IsNullOrWhiteSpace(path) || page is null) return string.Empty;
        return _sessionState.RecentFiles.FirstOrDefault(entry =>
                string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase))?
            .VideoBookmarks?.FirstOrDefault(bookmark =>
                bookmark.Magazine == page.Magazine
                && bookmark.Page == page.PageNumber
                && bookmark.Subpage == page.SubPage)?.Name ?? string.Empty;
    }

    private void UpdateVideoBookmarkLists()
    {
        UpdateVideoBookmarkList(VideoBookmarkListBox, VideoBookmarkInfoText, _squashFilePath);
    }

    private void UpdateVideoBookmarkList(ListBox list, TextBlock heading, string? path)
    {
        RecentFileEntry? file = string.IsNullOrWhiteSpace(path) ? null : _sessionState.RecentFiles.FirstOrDefault(entry =>
            string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase));
        List<VideoBookmarkEntry> bookmarks = file?.VideoBookmarks ?? new List<VideoBookmarkEntry>();
        List<PageBookmarkListEntry> entries = bookmarks
            .OrderBy(item => item.Magazine).ThenBy(item => item.Page).ThenBy(item => item.Subpage)
            .Select(bookmark => new PageBookmarkListEntry(
                bookmark,
                $"{bookmark.Magazine}{bookmark.Page:X2}-{bookmark.Subpage:X4} — {bookmark.Name}"))
            .ToList();
        _updatingPageBookmarkList = true;
        // The squash pane refreshes this list from a tunnelled PointerPressed, i.e.
        // before a click reaches the ListBox. Rebuilding the items then would
        // destroy the clicked container mid-click, so only rebuild on real changes.
        if (!list.Items.OfType<PageBookmarkListEntry>().SequenceEqual(entries)
            || list.Items.Count != entries.Count)
        {
            list.Items.Clear();
            foreach (PageBookmarkListEntry entry in entries)
                list.Items.Add(entry);
        }
        list.SelectedIndex = -1;
        _updatingPageBookmarkList = false;
        heading.Text = $"Page bookmarks ({bookmarks.Count})";
    }

    private void OnPageBookmarkSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingPageBookmarkList
            || _pageBookmarkNavigationPending
            || VideoBookmarkListBox.SelectedItem is not PageBookmarkListEntry selected)
            return;
        VideoBookmarkEntry bookmark = selected.Bookmark;
        var address = (bookmark.Magazine, bookmark.Page, bookmark.Subpage);
        if (_squashStore.GetInstances(address.Magazine, address.Page, address.Subpage).Count == 0)
            return;

        _pageBookmarkNavigationPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                SelectSquashAddress(address);
            }
            finally
            {
                _pageBookmarkNavigationPending = false;
            }
        }, DispatcherPriority.Background);
    }

    private void FitWindowToContent()
    {
        if (!IsVisible)
        {
            ClearValue(WidthProperty);
            ClearValue(HeightProperty);
            SizeToContent = SizeToContent.WidthAndHeight;
            InvalidateMeasure();
            return;
        }

        int request = ++_fitWindowRequest;
        Dispatcher.UIThread.Post(() =>
        {
            if (request != _fitWindowRequest || Content is not Control root) return;

            root.InvalidateMeasure();
            root.Measure(Size.Infinity);
            Size desiredSize = root.DesiredSize;
            if (desiredSize.Width <= 0 || desiredSize.Height <= 0) return;

            SizeToContent = SizeToContent.Manual;
            ClearValue(WidthProperty);
            ClearValue(HeightProperty);
            ClientSize = new Size(
                Math.Ceiling(desiredSize.Width),
                Math.Ceiling(desiredSize.Height));
        }, DispatcherPriority.Render);
    }

    private void InitializeNativeMenuReferences()
    {
        NativeMenu? menu = NativeMenu.GetMenu(this);
        if (menu is null) return;

        _nativeG0SubsetMenuItem = menu.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Page", StringComparison.Ordinal))?
            .Menu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "G0 subset", StringComparison.Ordinal));

        _nativeSecondaryG0SubsetMenuItem = menu.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Page", StringComparison.Ordinal))?
            .Menu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Secondary G0 subset", StringComparison.Ordinal));

        _nativeCreateSquashedStreamMenuItem = menu.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Page", StringComparison.Ordinal))?
            .Menu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Create squashed stream", StringComparison.Ordinal));

        _nativeApplySquashedRepairsMenuItem = menu.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Page", StringComparison.Ordinal))?
            .Menu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Apply squashed repairs to full broadcast…", StringComparison.Ordinal));

        NativeMenu? pageMenu = menu.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Page", StringComparison.Ordinal))?
            .Menu;
        _nativeBroadcastServiceDataMenuItem = pageMenu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Broadcast service data…", StringComparison.Ordinal));
        _nativeSwapSubpagesMenuItem = pageMenu?.Items.OfType<NativeMenuItem>()
            .FirstOrDefault(item => item.Header?.ToString() == "Swap subpages...");
        _nativeManageSquashedPagesMenuItem = pageMenu?.Items.OfType<NativeMenuItem>()
            .FirstOrDefault(item => item.Header?.ToString() == "Manage squashed pages…");
        _nativePreviousPageMenuItem = pageMenu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Previous page", StringComparison.Ordinal));
        _nativeNextPageMenuItem = pageMenu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Next page", StringComparison.Ordinal));
        _nativeSelectBroadcastSampleRangeMenuItem = pageMenu?.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Select full broadcast sample range…", StringComparison.Ordinal));

        if (menu.Items.Count > 0 && menu.Items[0] is NativeMenuItem { Menu: { } fileMenu })
        {
            _nativeOpenLiveVbiCaptureMenuItem = fileMenu.Items
                .OfType<NativeMenuItem>()
                .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Open VBI capture", StringComparison.Ordinal))?
                .Menu?.Items
                .OfType<NativeMenuItem>()
                .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Live capture…", StringComparison.Ordinal));
            _nativeOpenRecentMenuItem = fileMenu.Items
                .OfType<NativeMenuItem>()
                .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Open recent", StringComparison.Ordinal))
                ?? fileMenu.Items.ElementAtOrDefault(2) as NativeMenuItem;
            _nativeSaveCapturedStreamMenuItem = fileMenu.Items
                .OfType<NativeMenuItem>()
                .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Save captured stream…", StringComparison.Ordinal));
            _nativeSaveMenuItem = fileMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "Save");
            _nativeSaveAsMenuItem = fileMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "Save as…");
            _nativeBatchExportScreenshotsMenuItem = fileMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "Batch export screenshots…");
            _nativeCloseSquashedPageMenuItem = fileMenu.Items
                .OfType<NativeMenuItem>()
                .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Close squashed page", StringComparison.Ordinal));
            _nativeCloseFullBroadcastMenuItem = fileMenu.Items
                .OfType<NativeMenuItem>()
                .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Close full broadcast", StringComparison.Ordinal));
            _nativeExportVideoMenuItem = fileMenu.Items
                .OfType<NativeMenuItem>()
                .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Export video…", StringComparison.Ordinal));
        }

        if (menu.Items.Count > 1 && menu.Items[1] is NativeMenuItem { Menu: { } editMenu })
        {
            if (editMenu.Items.Count > 0) _nativeUndoMenuItem = editMenu.Items[0] as NativeMenuItem;
            if (editMenu.Items.Count > 1) _nativeRedoMenuItem = editMenu.Items[1] as NativeMenuItem;
        }

        if (menu.Items.Count > 2 && menu.Items[2] is NativeMenuItem { Menu: { } viewMenu })
        {
            _nativeX26EnhancementsMenuItem = viewMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "X/26 enhancements sidebar");
            _nativeVideoBookmarksMenuItem = viewMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "Page bookmarks sidebar");
            _nativeSuppressFlashMenuItem = viewMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "Suppress flash");
            _nativeRevealConcealedMenuItem = viewMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "Reveal");
            _nativeFastextCrcToolbarMenuItem = viewMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "Fastext and CRC toolbar");
            _nativeToolbarOnBottomMenuItem = viewMenu.Items.OfType<NativeMenuItem>()
                .FirstOrDefault(item => item.Header?.ToString() == "Toolbar on bottom");
        }

        _nativeDisableLiveVbiVideoPreviewMenuItem = menu.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => item.Header?.ToString() == "Options")?
            .Menu?.Items.OfType<NativeMenuItem>()
            .FirstOrDefault(item => item.Header?.ToString()
                == "Disable video preview in live VBI capture");
        _nativeLinkPaneNavigationMenuItem = menu.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => item.Header?.ToString() == "Options")?
            .Menu?.Items.OfType<NativeMenuItem>()
            .FirstOrDefault(item => item.Header?.ToString() == "Link pane navigation");
        _nativeLinkDoubleHeightCellsMenuItem = menu.Items
            .OfType<NativeMenuItem>()
            .FirstOrDefault(item => item.Header?.ToString() == "Options")?
            .Menu?.Items.OfType<NativeMenuItem>()
            .FirstOrDefault(item => item.Header?.ToString() == "Auto-select both double-height cells");
    }

    /// <summary>Copies one row (0=header, 1-24=body) from the currently displayed
    /// broadcast-stream page into the squash page, at the BYTE level - the captured
    /// display bytes are copied exactly and re-decoded via the same ApplyRow path used
    /// for live capture, so the squash page stays byte-for-byte faithful to what was
    /// actually broadcast. The packet's addressing (magazine, and on the header the
    /// page number, subcode and control bits) remains the squash page's own.</summary>
    private void OnTransferRowClicked(object? sender, RoutedEventArgs e)
    {
        if (_suppressNextTransferRowClick)
        {
            _suppressNextTransferRowClick = false;
            return;
        }
        if (sender is not Button btn || btn.Tag is not int row) return;
        if (row is < 0 or > 24) return; // grid only has rows 0-24 (25 rows total)
        if (BroadcastGrid.Page is not { } sourcePage) return;

        // Always write into the page currently visible in the left pane. This matters
        // after loading/navigating a squashed capture, where the visible page may no
        // longer be the original _squashPage instance created at startup.
        var targetPage = SquashGrid.Page ?? _squashPage;
        _squashPage = targetPage;
        EnsurePageHistory(targetPage);

        // Copy the captured display bytes exactly, but keep the target's magazine,
        // page number, subcode and control bits. Copying those too would save the
        // target page as another version of the source page. A row the capture never
        // received still transfers, so it can intentionally clear the target row.
        var raw = SquashPageOperations.CopyRowContent(sourcePage.RawRows[row], targetPage, row);

        // Keep the recovered page independent from the broadcast instance. Editing
        // the copied row later must never mutate the source capture's raw packet.
        PageAssembler.ApplyRow(targetPage, row, raw);
        CommitPageEdit(targetPage);

        // Page's grid is mutated in place, so the Avalonia Page property itself does
        // not change and cannot automatically trigger a redraw.
        SquashGrid.InvalidateVisual();
    }

    private static byte[] CreateBlankPacket(TeletextPage page, int row)
    {
        var packet = new byte[42];
        int magazineBits = page.Magazine == 8 ? 0 : page.Magazine & 0x07;
        int magazineRowAddress = magazineBits | (row << 3);

        packet[0] = Hamming.Encode84(magazineRowAddress & 0x0F);
        packet[1] = Hamming.Encode84((magazineRowAddress >> 4) & 0x0F);

        // A parity-protected teletext space is 0x20 (already has odd parity).
        Array.Fill(packet, (byte)0x20, 2, 40);

        if (row == 0)
        {
            packet[2] = Hamming.Encode84(page.PageNumber & 0x0F);
            packet[3] = Hamming.Encode84((page.PageNumber >> 4) & 0x0F);
            packet[4] = Hamming.Encode84(page.SubPage & 0x0F);
            packet[5] = Hamming.Encode84((page.SubPage >> 4) & 0x0F);
            packet[6] = Hamming.Encode84((page.SubPage >> 8) & 0x0F);
            packet[7] = Hamming.Encode84((page.SubPage >> 12) & 0x0F);
            packet[8] = Hamming.Encode84(0);
            packet[9] = Hamming.Encode84(0);
        }

        return packet;
    }

    private async void OnOpenClicked(object? sender, RoutedEventArgs e)
    {
        var files = await OpenFilePickerRememberingFolderAsync(new FilePickerOpenOptions
        {
            Title = "Open teletext broadcast capture",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("T42 teletext captures") { Patterns = new[] { "*.t42" } },
                FilePickerFileTypes.All
            }
        });

        var file = files.Count > 0 ? files[0] : null;
        if (file is null) return;

        string displayPath = file.Path.IsFile ? file.Path.LocalPath : file.Path.ToString();
        CaptureRecentFilePositions();
        await using var stream = await file.OpenReadAsync();
        await LoadBroadcastStreamAsync(stream, displayPath);
        await RememberFileAsync(file.Path.IsFile ? file.Path.LocalPath : null, broadcast: true);
    }

    private void OnNativeImportTtiTeletextClicked(object? sender, EventArgs e) =>
        OnImportTtiTeletextClicked(sender, new RoutedEventArgs());

    private async void OnImportTtiTeletextClicked(object? sender, RoutedEventArgs e)
    {
        if (_squashFileOpen && _squashDirty)
        {
            UnsavedCaptureCloseChoice choice = await ConfirmUnsavedSquashOnCloseAsync(
                "importing TTI pages");
            if (choice == UnsavedCaptureCloseChoice.Cancel) return;
            if (choice == UnsavedCaptureCloseChoice.Save
                && !await SaveSquashAsync(forcePicker: false))
                return;
        }

        IReadOnlyList<IStorageFile> files = await OpenFilePickerRememberingFolderAsync(
            new FilePickerOpenOptions
            {
                Title = "Import TTI teletext",
                AllowMultiple = true,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("TTI teletext pages") { Patterns = new[] { "*.tti", "*.ttix" } },
                    FilePickerFileTypes.All,
                },
            });
        if (files.Count == 0) return;

        var importer = new TtiImporter();
        var skipped = new List<string>();
        foreach (IStorageFile file in files)
        {
            try
            {
                await using Stream stream = await file.OpenReadAsync();
                if (importer.Read(stream) == 0) skipped.Add(file.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add($"{file.Name} ({ex.Message})");
            }
        }
        if (importer.SubpageCount == 0)
        {
            await ShowMessageAsync("Import TTI teletext", "No TTI pages were found in the selected files.");
            return;
        }

        var packets = new MemoryStream(importer.Packets.Count * 42);
        foreach (byte[] packet in importer.Packets) packets.Write(packet);
        packets.Position = 0;
        CaptureRecentFilePositions();
        await LoadSquashStreamAsync(packets, filePath: null);
        if (skipped.Count > 0)
            await ShowMessageAsync(
                "Import TTI teletext",
                $"Imported {importer.SubpageCount:N0} pages. These files contained no TTI pages:\n\n"
                + string.Join("\n", skipped));
    }

    private async void OnImportDvbTeletextClicked(object? sender, RoutedEventArgs e)
    {
        if (HasUnsavedCapturedStream())
        {
            UnsavedCaptureCloseChoice choice = await ConfirmUnsavedCapturedStreamOnCloseAsync();
            if (choice == UnsavedCaptureCloseChoice.Cancel) return;
            if (choice == UnsavedCaptureCloseChoice.Save
                && !await SaveCapturedStreamAsync())
                return;
        }

        IReadOnlyList<IStorageFile> files = await OpenFilePickerRememberingFolderAsync(
            new FilePickerOpenOptions
            {
                Title = "Import DVB teletext",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("MPEG transport streams")
                    {
                        Patterns = new[] { "*.ts", "*.mts", "*.m2ts", "*.trp", "*.tp" },
                    },
                    FilePickerFileTypes.All,
                },
            });
        IStorageFile? file = files.FirstOrDefault();
        if (file is null) return;
        if (!file.Path.IsFile)
        {
            await ShowMessageAsync(
                "Import DVB teletext",
                "DVB teletext import currently requires a local transport-stream file.");
            return;
        }

        string inputPath = file.Path.LocalPath;
        using var cancellation = new CancellationTokenSource();
        var progressBar = new ProgressBar
        {
            Width = 500,
            Minimum = 0,
            Maximum = 100,
        };
        var progressText = new TextBlock
        {
            Text = "Searching for DVB teletext services…",
            Foreground = Brushes.LightGray,
        };
        var cancelButton = new Button
        {
            Content = "Cancel",
            Width = 90,
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var progressDialog = new Window
        {
            Title = "Importing DVB teletext",
            Width = 550,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Reading {Path.GetFileName(inputPath)}",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    progressBar,
                    progressText,
                    cancelButton,
                },
            },
        };
        bool operationFinished = false;
        cancelButton.Click += (_, _) =>
        {
            cancelButton.IsEnabled = false;
            progressText.Text = "Cancelling…";
            cancellation.Cancel();
        };
        progressDialog.Closing += (_, args) =>
        {
            if (operationFinished) return;
            args.Cancel = true;
            cancelButton.IsEnabled = false;
            progressText.Text = "Cancelling…";
            cancellation.Cancel();
        };
        IProgress<DvbTeletextExtractionProgress> progress =
            new Progress<DvbTeletextExtractionProgress>(value =>
            {
                progressBar.Value = Math.Clamp(value.Percent, 0, 100);
                progressText.Text =
                    $"{value.BytesRead / (1024.0 * 1024.0):N1} of "
                    + $"{value.TotalBytes / (1024.0 * 1024.0):N1} MiB "
                    + $"({value.Percent:0}%)";
            });

        DvbTeletextExtractionResult? extraction = null;
        Exception? failure = null;
        progressDialog.Show(this);
        await Task.Yield();
        try
        {
            extraction = await Task.Run(() =>
            {
                using var input = new FileStream(
                    inputPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1024 * 1024, FileOptions.SequentialScan);
                return DvbTeletextExtractor.Extract(input, progress, cancellation.Token);
            }, cancellation.Token);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            operationFinished = true;
            progressDialog.Close();
        }

        if (failure is OperationCanceledException || cancellation.IsCancellationRequested)
            return;
        if (failure is not null)
        {
            await ShowMessageAsync("Could not import DVB teletext", failure.Message);
            return;
        }
        if (extraction is null || extraction.Services.Count == 0)
        {
            await ShowMessageAsync(
                "Import DVB teletext",
                "No valid DVB teletext service was found in the selected transport stream.");
            return;
        }

        DvbTeletextService? service = await SelectDvbTeletextServiceAsync(extraction.Services);
        if (service is null) return;

        CaptureRecentFilePositions();
        HideUntitledUnmodifiedSquashForBroadcast();
        await using var decoded = new MemoryStream(service.T42Data, writable: false);
        await LoadBroadcastStreamAsync(decoded, filePath: null);
        _broadcastFilePath = null;
        _sessionState.BroadcastFilePath = null;
        _broadcastHasAppliedRepairs = false;
        BroadcastInfoText.Text = $"Full broadcast — DVB teletext · PID 0x{service.Pid:X}";
        BroadcastFilePathText.Text =
            $"{inputPath} · PID 0x{service.Pid:X} — Pages: {_store.TotalInstanceCount}";
        UpdateSaveCapturedStreamMenuVisibility();
        UpdateWindowAndPaneTitles();
        SaveSessionState();

        await ShowMessageAsync(
            "DVB teletext imported",
            $"Imported {service.PacketCount:N0} Teletext packets from {service.DisplayName}.\n\n"
            + "The decoded full broadcast is open as Untitled. Use Save captured stream to save it as a T42 file.");
    }

    private async Task<DvbTeletextService?> SelectDvbTeletextServiceAsync(
        IReadOnlyList<DvbTeletextService> services)
    {
        if (services.Count == 1) return services[0];

        string[] labels = services.Select(service => service.DisplayName).ToArray();
        var combo = new ComboBox
        {
            Width = 520,
            ItemsSource = labels,
            SelectedIndex = 0,
        };
        var details = new TextBlock
        {
            Width = 520,
            Foreground = Brushes.LightGray,
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
        };
        void UpdateDetails()
        {
            int index = Math.Clamp(combo.SelectedIndex, 0, services.Count - 1);
            DvbTeletextService selected = services[index];
            details.Text = selected.Descriptors.Count == 0
                ? "No teletext descriptor metadata was present; the service was identified from valid DVB teletext data units."
                : string.Join("\n", selected.Descriptors.Select(descriptor =>
                    $"{descriptor.Language} · page {descriptor.Magazine}{descriptor.PageNumber:00} · type {descriptor.TeletextType}"));
        }
        combo.SelectionChanged += (_, _) => UpdateDetails();
        var importButton = new Button { Content = "Import", Width = 90, IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", Width = 90, IsCancel = true };
        var dialog = new Window
        {
            Title = "Choose DVB teletext service",
            Width = 570,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Teletext service" },
                    combo,
                    details,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, importButton },
                    },
                },
            },
        };
        DvbTeletextService? result = null;
        cancelButton.Click += (_, _) => dialog.Close();
        importButton.Click += (_, _) =>
        {
            int index = Math.Clamp(combo.SelectedIndex, 0, services.Count - 1);
            result = services[index];
            dialog.Close();
        };
        UpdateDetails();
        await dialog.ShowDialog(this);
        return result;
    }

    private bool _openingDroppedFile;

    private void OnTeletextGridDragOver(object? sender, DragEventArgs e)
    {
        bool hasFile = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().Any() == true;
        e.DragEffects = hasFile && !_openingDroppedFile ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnTeletextGridDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        IStorageFile? file = e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().FirstOrDefault();
        if (file is null || _openingDroppedFile) return;
        _openingDroppedFile = true;
        try
        {
            string displayPath = file.Path.IsFile ? file.Path.LocalPath : file.Path.ToString();
            CaptureFileKind kind;
            await using (var probe = await file.OpenReadAsync())
                kind = await Task.Run(() => CaptureFileDetector.DetectAsync(probe, file.Name));
            if (kind == CaptureFileKind.Unknown)
            {
                await ShowMessageAsync("Could not identify dropped file",
                    "No T42 packet stream was detected. Raw VBI captures should use a .vbi or .tbc extension.");
                return;
            }
            if (kind == CaptureFileKind.RawVbi)
            {
                await OpenVbiCaptureFileAsync(file);
                return;
            }
            CaptureRecentFilePositions();
            await using var stream = await file.OpenReadAsync();

            if (kind == CaptureFileKind.FullBroadcast)
            {
                await LoadBroadcastStreamAsync(stream, displayPath);
                await RememberFileAsync(
                    file.Path.IsFile ? file.Path.LocalPath : null,
                    broadcast: true);
            }
            else
            {
                bool openedAsBroadcast = await LoadSquashStreamAsync(stream, displayPath);
                await RememberFileAsync(
                    file.Path.IsFile ? file.Path.LocalPath : null,
                    broadcast: openedAsBroadcast);
            }
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not open dropped file", ex.Message);
        }
        finally
        {
            _openingDroppedFile = false;
        }
    }

    private sealed record LiveCaptureInterface(string Name, string Path, string Kind)
    {
        public bool IsUsermodeVgb100 => Kind == UsermodeVgb100Kind;

        public override string ToString() => Name;
    }

    private const string UsermodeVgb100Kind = "libusb";

    private sealed record UsermodeVideoInput(Vgb100Input Input, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record UsermodeVideoStandard(Vgb100Standard Standard, string Name)
    {
        public override string ToString() => Name;
    }

    private async void OnOpenLiveVbiCaptureClicked(object? sender, RoutedEventArgs e)
    {
        _sessionState.CustomCaptureCardPresets ??= new List<CaptureCardPreset>();
        List<CaptureCardPreset> presets = BuiltInCaptureCardPresets
            .Concat(_sessionState.CustomCaptureCardPresets)
            .ToList();
        // The live driver reports its raw VBI format only after its stream is open.
        // This transient choice is deliberately not offered for VBI files.
        presets.Insert(0, new CaptureCardPreset
        {
            Name = "Auto detect",
            Chipset = "Driver reported",
            Interface = "Live capture",
            LineLength = 0,
            FieldLines = 0,
            IsAutoDetected = true,
        });
        var interfaceCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var asyncModeReadCheckBox = new CheckBox
        {
            Content = "Async mode read",
            IsVisible = OperatingSystem.IsLinux(),
            IsChecked = _sessionState.LinuxVbiAsyncModeRead,
        };
        var cardNameText = new TextBlock
        {
            Text = "Capture card: —",
            Foreground = Brushes.LightGray,
            TextWrapping = TextWrapping.Wrap,
        };
        var inputCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        var standardCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
        var presetCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = presets,
            IsEnabled = false,
        };
        presetCombo.SelectedItem = presets.FirstOrDefault(p =>
                                       string.Equals(p.Name, _sessionState.LastCaptureCardPresetName, StringComparison.OrdinalIgnoreCase))
                                   ?? presets.FirstOrDefault();
        var statusText = new TextBlock
        {
            Foreground = Brushes.LightGray,
            TextWrapping = TextWrapping.Wrap,
        };
        bool disableVideoPreview = _sessionState.DisableLiveVbiVideoPreview ?? false;
        var previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            IsVisible = !disableVideoPreview,
        };
        var previewDisabledText = new TextBlock
        {
            Text = "Live video preview is disabled in Options.",
            Foreground = Brushes.LightGray,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            IsVisible = disableVideoPreview,
        };
        var previewContent = new Grid
        {
            Children = { previewImage, previewDisabledText },
        };
        var previewStatusText = new TextBlock
        {
            Text = disableVideoPreview
                ? "Only VBI interface will be opened."
                : OperatingSystem.IsWindows()
                ? "DirectShow preview will appear after a capture device is selected."
                : _ffmpegPath is null
                ? "FFmpeg is required to display the live video preview."
                : "Video preview will appear after a VBI interface is selected.",
            Foreground = Brushes.LightGray,
            TextWrapping = TextWrapping.Wrap,
        };
        var previewBorder = new Border
        {
            Width = 440,
            // PAL/NTSC analogue video uses non-square stored pixels. Present the
            // preview at its normal 4:3 display aspect instead of the raw 720x576
            // (5:4) storage aspect or the previous 16:9-shaped preview area.
            Height = 330,
            Background = Brushes.Black,
            BorderBrush = new SolidColorBrush(Color.Parse("#3f3f46")),
            BorderThickness = new Thickness(1),
            Child = previewContent,
        };
        var refreshButton = new Button { Content = "Refresh", Width = 90, HorizontalAlignment = HorizontalAlignment.Right };
        var useButton = new Button { Content = "Start capture", Width = 110, IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", Width = 90, IsCancel = true };
        var extraRoll = CreateVbiExtraRollControl();
        var tapeFormat = CreateVbiTapeFormatControl();
        var decodingMethod = CreateVbiDecodingMethodControl(tapeFormat);
        var equalizeLineLevels = CreateVbiEqualizeLineLevelsCheckBox();
        ComboBox rawVbiStorageCombo = CreateRawVbiStorageCombo();
        var liveDeconvolutionCheckBox = new CheckBox
        {
            Content = "Live deconvolution",
            IsChecked = _liveDeconvolutionEnabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(
            liveDeconvolutionCheckBox,
            "Decodes Teletext while capturing. It can be switched on again in the capture window.");
        var hostServerCheckBox = new CheckBox
        {
            Content = "Host VBI on TCP port",
            IsChecked = _sessionState.HostLiveVbiServer == true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(
            hostServerCheckBox,
            "Streams the raw VBI to receivers on the local network; open it there with Open VBI TCP stream");
        var serverPort = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 65535,
            Increment = 1,
            FormatString = "0",
            Value = Math.Clamp(_sessionState.LiveVbiServerPort ?? VbiTcpServer.DefaultPort, 1, 65535),
            Width = 120,
            Height = 34,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = hostServerCheckBox.IsChecked == true,
        };
        LiveRawVbiStorage SelectedRawVbiStorage() => SelectedRawVbiStorageOf(rawVbiStorageCombo);
        var keepEmptyPacketsCheckBox = new CheckBox
        {
            Content = "Preserve capture timing",
            IsChecked = _sessionState.KeepEmptyLiveCapturePackets == true,
        };
        ToolTip.SetTip(
            keepEmptyPacketsCheckBox,
            "Keeps an output record for every captured line, including lines that could not be decoded");
        var dialog = new Window
        {
            Title = "Live VBI capture",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Grid
            {
                Margin = new Thickness(20),
                ColumnDefinitions = new ColumnDefinitions("Auto,Auto"),
                // Raw VBI and capture rows line up with the hosting and start controls.
                RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
                ColumnSpacing = 20,
                RowSpacing = 12,
                [Grid.IsSharedSizeScopeProperty] = true,
                Children =
                {
                    new StackPanel
                    {
                        Width = 480,
                        Spacing = 12,
                        Children =
                        {
                            new Grid
                            {
                                ColumnDefinitions = new ColumnDefinitions("*,*"),
                                ColumnSpacing = 12,
                                Children =
                                {
                                    new StackPanel
                                    {
                                        Spacing = 6,
                                        Children =
                                        {
                                            new TextBlock { Text = "VBI interface", FontWeight = FontWeight.SemiBold },
                                            interfaceCombo,
                                            cardNameText,
                                        },
                                    },
                                    new StackPanel
                                    {
                                        [Grid.ColumnProperty] = 1,
                                        Spacing = 6,
                                        Children =
                                        {
                                            new TextBlock { Text = "Capture card preset", FontWeight = FontWeight.SemiBold },
                                            presetCombo,
                                            asyncModeReadCheckBox,
                                        },
                                    },
                                },
                            },
                            new Grid
                            {
                                ColumnDefinitions = new ColumnDefinitions("*,*"),
                                ColumnSpacing = 12,
                                Children =
                                {
                                    new StackPanel
                                    {
                                        Spacing = 6,
                                        Children =
                                        {
                                            new TextBlock { Text = "Video input", FontWeight = FontWeight.SemiBold },
                                            inputCombo,
                                        },
                                    },
                                    new StackPanel
                                    {
                                        [Grid.ColumnProperty] = 1,
                                        Spacing = 6,
                                        Children =
                                        {
                                            new TextBlock { Text = "Video standard", FontWeight = FontWeight.SemiBold },
                                            standardCombo,
                                        },
                                    },
                                },
                            },
                            // Refresh sits right below the dropdowns, beside the status line.
                            new Grid
                            {
                                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                                ColumnSpacing = 12,
                                Children =
                                {
                                    statusText,
                                    new Border
                                    {
                                        [Grid.ColumnProperty] = 1,
                                        VerticalAlignment = VerticalAlignment.Top,
                                        Child = refreshButton,
                                    },
                                },
                            },
                            CreateVbiDecodingMethodPanel(decodingMethod),
                            CreateVbiTapeFormatPanel(tapeFormat),
                            CreateVbiExtraRollPanel(extraRoll),
                        },
                    },
                    // The video preview sits beside the settings to keep the dialog low.
                    new StackPanel
                    {
                        [Grid.ColumnProperty] = 1,
                        Width = 440,
                        Spacing = 8,
                        Children =
                        {
                            previewBorder,
                            previewStatusText,
                        },
                    },
                    new Grid
                    {
                        [Grid.RowProperty] = 1,
                        Width = 480,
                        Margin = new Thickness(0, 4),
                        ColumnDefinitions = CreateVbiOptionColumns(),
                        ColumnSpacing = 12,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "Raw VBI",
                                FontWeight = FontWeight.SemiBold,
                                VerticalAlignment = VerticalAlignment.Center,
                            },
                            new Border
                            {
                                [Grid.ColumnProperty] = 1,
                                [Grid.ColumnSpanProperty] = 2,
                                Child = rawVbiStorageCombo,
                            },
                        },
                    },
                    new StackPanel
                    {
                        [Grid.RowProperty] = 1,
                        [Grid.ColumnProperty] = 1,
                        Orientation = Orientation.Horizontal,
                        VerticalAlignment = VerticalAlignment.Center,
                        Spacing = 12,
                        Children = { hostServerCheckBox, serverPort },
                    },
                    // The checkboxes may run on under the preview, left of the buttons.
                    new StackPanel
                    {
                        [Grid.RowProperty] = 2,
                        [Grid.ColumnSpanProperty] = 2,
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Spacing = 24,
                        Children = { keepEmptyPacketsCheckBox, equalizeLineLevels, liveDeconvolutionCheckBox },
                    },
                    new StackPanel
                    {
                        [Grid.RowProperty] = 2,
                        [Grid.ColumnProperty] = 1,
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, useButton },
                    },
                },
            },
        };

        LinuxV4l2DeviceInfo? selectedDevice = null;
        DirectShowDeviceInfo? selectedDirectShowDevice = null;
        string? selectedVideoInterface = null;
        Task linuxPreviewTask = Task.CompletedTask;
        WindowsDirectShowPreview? directShowPreview = null;
        Vgb100VbiCaptureStream? usermodePreview = null;
        LatestUiPreview<DirectShowPreviewFrame>? directShowPreviewUpdates = null;
        LatestUiPreview<byte[]>? linuxPreviewUpdates = null;
        CancellationTokenSource? previewCancellation = null;
        int previewGeneration = 0;
        bool suppressInterfaceSelection = false;
        bool suppressPreviewRestart = false;

        void ClearPreviewImage()
        {
            if (previewImage.Source is IDisposable source)
                source.Dispose();
            previewImage.Source = null;
        }

        void StopPreview()
        {
            directShowPreviewUpdates?.Clear();
            directShowPreviewUpdates = null;
            linuxPreviewUpdates?.Clear();
            linuxPreviewUpdates = null;
            directShowPreview?.Dispose();
            directShowPreview = null;
            if (usermodePreview is { } closingUsermodePreview)
            {
                // Release the USB device off the UI thread; reopening waits for it.
                usermodePreview = null;
                Task previousPreviewTask = linuxPreviewTask;
                linuxPreviewTask = Task.Run(async () =>
                {
                    await previousPreviewTask;
                    closingUsermodePreview.Dispose();
                });
            }
            previewCancellation?.Cancel();
            previewCancellation?.Dispose();
            previewCancellation = null;
            previewGeneration++;
        }

        async Task RestartPreviewAsync()
        {
            if (suppressPreviewRestart) return;
            StopPreview();
            int restartGeneration = previewGeneration;
            await linuxPreviewTask;
            if (restartGeneration != previewGeneration) return;
            ClearPreviewImage();
            if (disableVideoPreview)
            {
                previewStatusText.Text =
                    "Only VBI interface will be opened.";
                return;
            }
            if (interfaceCombo.SelectedItem is LiveCaptureInterface { IsUsermodeVgb100: true } usermodeInterface)
            {
                if (inputCombo.SelectedItem is not UsermodeVideoInput usermodeVideoInput
                    || standardCombo.SelectedItem is not UsermodeVideoStandard usermodeVideoStandard) return;
                int usermodeGeneration = ++previewGeneration;
                previewStatusText.Text = $"Opening video preview from {usermodeInterface.Name}…";
                const int usermodePreviewWidth = 440;
                const int usermodePreviewHeight = 330;
                var usermodePreviewUpdates = new LatestUiPreview<byte[]>(pixels =>
                {
                    if (usermodeGeneration != previewGeneration) return;
                    try
                    {
                        if (previewImage.Source is not WriteableBitmap bitmap)
                        {
                            bitmap = new WriteableBitmap(
                                new PixelSize(usermodePreviewWidth, usermodePreviewHeight),
                                new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
                            previewImage.Source = bitmap;
                        }
                        UpdateBgraBitmap(bitmap, pixels, usermodePreviewWidth, usermodePreviewHeight);
                        previewImage.InvalidateVisual();
                        previewStatusText.Text = $"Live preview · 4:3 · {usermodeInterface.Name} · {usermodeVideoInput.Name} · {usermodeVideoStandard.Name}";
                    }
                    catch (Exception ex)
                    {
                        previewStatusText.Text = $"Video preview frame failed: {ex.Message}";
                    }
                });
                linuxPreviewUpdates = usermodePreviewUpdates;
                // The open runs inside linuxPreviewTask so that a restart or the
                // capture start waits until the device is released.
                linuxPreviewTask = Task.Run(async () =>
                {
                    try
                    {
                        Vgb100DeviceInfo device = Vgb100VbiCaptureStream.Enumerate()
                            .FirstOrDefault(info => info.Path == usermodeInterface.Path)
                            ?? throw new IOException($"{usermodeInterface.Name} is no longer connected.");
                        Vgb100VbiCaptureStream stream =
                            Vgb100VbiCaptureStream.Open(device, usermodeVideoInput.Input, enableVideo: true,
                                usermodeVideoStandard.Standard);
                        bool current = await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (usermodeGeneration != previewGeneration) return false;
                            usermodePreview = stream;
                            stream.VideoFrameCaptured = frame =>
                                usermodePreviewUpdates.Post(
                                    BuildVideoPreviewBgra(frame, usermodePreviewWidth, usermodePreviewHeight));
                            if (stream.VideoError is { } videoError)
                                previewStatusText.Text = videoError;
                            return true;
                        });
                        if (!current) stream.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (usermodeGeneration == previewGeneration)
                                previewStatusText.Text = $"Video preview unavailable: {ex.Message}";
                        });
                    }
                });
                return;
            }
            if (OperatingSystem.IsWindows())
            {
                if (interfaceCombo.SelectedItem is not LiveCaptureInterface captureInterface
                    || inputCombo.SelectedItem is not DirectShowVideoInput selectedDirectShowInput
                    || standardCombo.SelectedItem is not DirectShowVideoStandard selectedDirectShowStandard)
                    return;

                int windowsGeneration = ++previewGeneration;
                previewStatusText.Text = $"Opening DirectShow preview from {captureInterface.Name}…";
                try
                {
                    var previewUpdates = new LatestUiPreview<DirectShowPreviewFrame>(frame =>
                    {
                        if (windowsGeneration != previewGeneration) return;
                        try
                        {
                            var bitmap = new WriteableBitmap(
                                new PixelSize(frame.Width, frame.Height),
                                new Vector(96, 96),
                                PixelFormat.Bgra8888,
                                AlphaFormat.Opaque);
                            using (ILockedFramebuffer locked = bitmap.Lock())
                            {
                                for (int row = 0; row < frame.Height; row++)
                                    Marshal.Copy(
                                        frame.Bgra, row * frame.Stride,
                                        IntPtr.Add(locked.Address, row * locked.RowBytes),
                                        frame.Stride);
                            }
                            if (previewImage.Source is IDisposable oldSource)
                                oldSource.Dispose();
                            previewImage.Source = bitmap;
                        }
                        catch (Exception ex)
                        {
                            previewStatusText.Text = $"DirectShow preview frame failed: {ex.Message}";
                        }
                    });
                    directShowPreviewUpdates = previewUpdates;
                    directShowPreview = await Task.Run(() => new WindowsDirectShowPreview(
                        captureInterface.Name,
                        selectedDirectShowInput,
                        selectedDirectShowStandard,
                        frame => previewUpdates.Post(frame)));
                    previewStatusText.Text = $"Live DirectShow preview · {selectedDirectShowInput.Name} · {selectedDirectShowStandard.Name}";
                }
                catch (Exception ex)
                {
                    if (windowsGeneration == previewGeneration)
                        previewStatusText.Text = $"DirectShow preview unavailable: {ex.Message}";
                }
                return;
            }

            if (!OperatingSystem.IsLinux()
                || selectedDevice is null
                || selectedVideoInterface is null
                || inputCombo.SelectedItem is not LinuxV4l2Input selectedInput
                || standardCombo.SelectedItem is not LinuxV4l2Standard selectedStandard)
                return;

            int generation = ++previewGeneration;
            string videoPath = selectedVideoInterface;
            previewStatusText.Text = $"Opening preview from {videoPath}…";
            previewCancellation = new CancellationTokenSource();
            CancellationToken token = previewCancellation.Token;
            const int previewWidth = 440;
            const int previewHeight = 330;
            var nativePreviewUpdates = new LatestUiPreview<byte[]>(pixels =>
            {
                if (generation != previewGeneration) return;
                try
                {
                    if (previewImage.Source is not WriteableBitmap bitmap)
                    {
                        bitmap = new WriteableBitmap(
                            new PixelSize(previewWidth, previewHeight),
                            new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
                        previewImage.Source = bitmap;
                    }
                    UpdateBgraBitmap(bitmap, pixels, previewWidth, previewHeight);
                    previewImage.InvalidateVisual();
                    previewStatusText.Text = $"Live preview · 4:3 · {videoPath} · {selectedInput.Name} · {selectedStandard.Name}";
                }
                catch (Exception ex)
                {
                    previewStatusText.Text = $"Video preview frame failed: {ex.Message}";
                }
            });
            linuxPreviewUpdates = nativePreviewUpdates;
            linuxPreviewTask = Task.Run(async () =>
            {
                try
                {
                    await LinuxVbiCaptureStream.CaptureVideoFramesAsync(
                        videoPath, TimeSpan.Zero,
                        frame =>
                        {
                            nativePreviewUpdates.Post(BuildVideoPreviewBgra(frame, previewWidth, previewHeight));
                            return !token.IsCancellationRequested;
                        },
                        token, selectedInput.Index, selectedStandard.Id).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (generation == previewGeneration && !token.IsCancellationRequested)
                            previewStatusText.Text = $"Video preview unavailable: {ex.Message}";
                    });
                }
            });
        }

        void UpdateStartButton()
        {
            if (interfaceCombo.SelectedItem is LiveCaptureInterface { IsUsermodeVgb100: true })
            {
                useButton.IsEnabled = presetCombo.SelectedItem is CaptureCardPreset
                                      && inputCombo.SelectedItem is UsermodeVideoInput
                                      && standardCombo.SelectedItem is UsermodeVideoStandard;
                return;
            }
            bool linuxSelectionComplete = !OperatingSystem.IsLinux()
                || selectedDevice is not null
                && inputCombo.SelectedItem is LinuxV4l2Input
                && standardCombo.SelectedItem is LinuxV4l2Standard;
            bool windowsSelectionComplete = !OperatingSystem.IsWindows()
                || selectedDirectShowDevice is not null
                && selectedDirectShowDevice.HasVbiPin
                && inputCombo.SelectedItem is DirectShowVideoInput
                && standardCombo.SelectedItem is DirectShowVideoStandard;
            useButton.IsEnabled = interfaceCombo.SelectedItem is LiveCaptureInterface
                                  && presetCombo.SelectedItem is CaptureCardPreset
                                  && linuxSelectionComplete
                                  && windowsSelectionComplete;
        }

        async Task LoadSelectedVbiDeviceAsync()
        {
            selectedDevice = null;
            selectedDirectShowDevice = null;
            selectedVideoInterface = null;
            StopPreview();
            ClearPreviewImage();
            cardNameText.Text = "Capture card: —";
            inputCombo.ItemsSource = null;
            standardCombo.ItemsSource = null;
            inputCombo.IsEnabled = false;
            standardCombo.IsEnabled = false;
            presetCombo.IsEnabled = false;
            statusText.Foreground = Brushes.LightGray;
            UpdateStartButton();
            if (interfaceCombo.SelectedItem is not LiveCaptureInterface captureInterface)
                return;

            if (captureInterface.IsUsermodeVgb100)
            {
                cardNameText.Text = "Capture card: August VGB100 (CX23102)";
                List<UsermodeVideoInput> inputs =
                [
                    new(Vgb100Input.Composite, "Composite"),
                    new(Vgb100Input.SVideo, "S-Video"),
                ];
                suppressPreviewRestart = true;
                inputCombo.ItemsSource = inputs;
                inputCombo.SelectedItem = inputs.FirstOrDefault(input =>
                                              (int)input.Input == _sessionState.LastLiveCaptureInput)
                                          ?? inputs[0];
                inputCombo.IsEnabled = true;
                List<UsermodeVideoStandard> standards =
                [
                    new(Vgb100Standard.Pal, "PAL"),
                    new(Vgb100Standard.Secam, "SECAM"),
                    new(Vgb100Standard.NtscM, "NTSC-M"),
                    new(Vgb100Standard.NtscJ, "NTSC-J"),
                    new(Vgb100Standard.PalM, "PAL-M"),
                    new(Vgb100Standard.PalN, "PAL-N"),
                ];
                standardCombo.ItemsSource = standards;
                standardCombo.SelectedItem = standards.FirstOrDefault(standard =>
                                                 (ulong)standard.Standard == _sessionState.LastLiveCaptureStandard)
                                             ?? standards[0];
                standardCombo.IsEnabled = true;
                suppressPreviewRestart = false;
                presetCombo.IsEnabled = true;
                statusText.Foreground = Brushes.LightGray;
                statusText.Text = OperatingSystem.IsWindows()
                    ? "Usermode libusb driver. The card needs the WinUSB driver (for example installed with Zadig)."
                    : "Usermode libusb driver.";
                await RestartPreviewAsync();
                UpdateStartButton();
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                statusText.Text = $"Reading DirectShow properties for {captureInterface.Name}…";
                cardNameText.Text = "Capture card: reading…";
                try
                {
                    DirectShowDeviceInfo device = await Task.Run(() =>
                        WindowsDirectShowCapture.QueryDevice(captureInterface.Name));
                    if (interfaceCombo.SelectedItem is not LiveCaptureInterface current
                        || !string.Equals(current.Path, captureInterface.Path, StringComparison.Ordinal))
                        return;

                    selectedDirectShowDevice = device;
                    cardNameText.Text = $"Capture card: {device.Name}";
                    List<DirectShowVideoInput> inputs = device.Inputs.ToList();
                    inputCombo.ItemsSource = inputs;
                    inputCombo.SelectedItem = inputs.FirstOrDefault(input =>
                                                   input.PinIndex == _sessionState.LastLiveCaptureInput)
                                               ?? inputs.FirstOrDefault(input =>
                                                   input.PinIndex == device.CurrentInputPin)
                                               ?? inputs.FirstOrDefault();
                    inputCombo.IsEnabled = inputs.Count > 0;

                    List<DirectShowVideoStandard> standards = device.Standards.ToList();
                    standardCombo.ItemsSource = standards;
                    standardCombo.SelectedItem = standards.FirstOrDefault(standard =>
                                                      (ulong)(int)standard.Value == _sessionState.LastLiveCaptureStandard)
                                                  ?? standards.FirstOrDefault(standard =>
                                                      standard.Value == device.CurrentStandard)
                                                  ?? standards.FirstOrDefault();
                    standardCombo.IsEnabled = standards.Count > 0;
                    presetCombo.IsEnabled = true;
                    if (device.HasVbiPin)
                    {
                        statusText.Foreground = Brushes.LightGreen;
                        statusText.Text = string.IsNullOrWhiteSpace(device.VbiPinName)
                            ? "VBI output detected. Inputs and analogue TV standards are reported by the DirectShow driver."
                            : $"VBI output detected: {device.VbiPinName}. Inputs and analogue TV standards are reported by the DirectShow driver.";
                    }
                    else
                    {
                        statusText.Foreground = Brushes.OrangeRed;
                        statusText.Text = "This capture device does not expose a DirectShow VBI output pin. Live VBI capture is unavailable.";
                    }
                }
                catch (Exception ex)
                {
                    statusText.Foreground = Brushes.OrangeRed;
                    cardNameText.Text = "Capture card: unavailable";
                    statusText.Text = $"Could not inspect {captureInterface.Name}: {ex.Message}";
                }
                UpdateStartButton();
                return;
            }

            if (!OperatingSystem.IsLinux())
            {
                presetCombo.IsEnabled = true;
                UpdateStartButton();
                return;
            }

            statusText.Text = $"Reading {captureInterface.Path}…";
            cardNameText.Text = "Capture card: reading…";
            try
            {
                LinuxV4l2DeviceInfo device = await Task.Run(() =>
                    LinuxVbiCaptureStream.QueryDevice(captureInterface.Path));
                if (interfaceCombo.SelectedItem is not LiveCaptureInterface current
                    || !string.Equals(current.Path, captureInterface.Path, StringComparison.Ordinal))
                    return;

                selectedDevice = device;
                selectedVideoInterface = await Task.Run(() => FindRelatedLinuxVideoInterface(device.BusInfo));
                cardNameText.Text = $"Capture card: {device.Card}";
                suppressPreviewRestart = true;
                List<LinuxV4l2Input> inputs = device.Inputs.ToList();
                inputCombo.ItemsSource = inputs;
                inputCombo.SelectedItem = inputs.FirstOrDefault(input =>
                                               input.Index == _sessionState.LastLiveCaptureInput)
                                           ?? inputs.FirstOrDefault(input => input.Index == device.CurrentInputIndex)
                                           ?? inputs.FirstOrDefault();
                inputCombo.IsEnabled = inputs.Count > 0;
                RefreshStandardsForInput();
                suppressPreviewRestart = false;
                presetCombo.IsEnabled = true;
                statusText.Text = selectedVideoInterface is null
                    ? $"{device.Driver} · no related video interface was found."
                    : $"{device.Driver} · video interface {selectedVideoInterface}";
                if (selectedVideoInterface is null)
                    previewStatusText.Text = "No video interface belonging to this VBI device was found.";
                await RestartPreviewAsync();
            }
            catch (Exception ex)
            {
                cardNameText.Text = "Capture card: unavailable";
                statusText.Text = $"Could not inspect {captureInterface.Path}: {ex.Message}";
            }
            UpdateStartButton();
        }

        void RefreshStandardsForInput()
        {
            if (selectedDevice is null || inputCombo.SelectedItem is not LinuxV4l2Input input)
            {
                standardCombo.ItemsSource = null;
                standardCombo.IsEnabled = false;
                UpdateStartButton();
                return;
            }

            List<LinuxV4l2Standard> standards = selectedDevice.Standards
                .Where(standard => (standard.Id & input.SupportedStandards) != 0)
                .ToList();
            standardCombo.ItemsSource = standards;
            standardCombo.SelectedItem = standards.FirstOrDefault(standard =>
                                                 standard.Id == _sessionState.LastLiveCaptureStandard)
                                             ?? standards.FirstOrDefault(standard =>
                                                 standard.Id == selectedDevice.CurrentStandardId)
                                             ?? standards.FirstOrDefault(standard =>
                                                 (standard.Id & selectedDevice.CurrentStandardId) != 0)
                                             ?? standards.FirstOrDefault();
            standardCombo.IsEnabled = standards.Count > 0;
            UpdateStartButton();
        }

        async Task RefreshInterfacesAsync()
        {
            refreshButton.IsEnabled = false;
            useButton.IsEnabled = false;
            statusText.Foreground = Brushes.LightGray;
            statusText.Text = "Searching for capture interfaces…";
            string? currentPath = (interfaceCombo.SelectedItem as LiveCaptureInterface)?.Path;
            List<LiveCaptureInterface> interfaces = await DiscoverLiveCaptureInterfacesAsync();
            interfaceCombo.ItemsSource = interfaces;
            suppressInterfaceSelection = true;
            interfaceCombo.SelectedItem = interfaces.FirstOrDefault(item =>
                                                  string.Equals(item.Path, currentPath, StringComparison.Ordinal))
                                              ?? interfaces.FirstOrDefault(item =>
                                                  string.Equals(item.Path, _sessionState.LastLiveCaptureInterface, StringComparison.Ordinal))
                                              ?? interfaces.FirstOrDefault();
            suppressInterfaceSelection = false;
            statusText.Text = interfaces.Count > 0
                ? OperatingSystem.IsMacOS()
                    ? $"Found {interfaces.Count} capture interface(s)."
                    : OperatingSystem.IsLinux()
                        ? $"Found {interfaces.Count} Linux VBI device(s)."
                        : $"Found {interfaces.Count} DirectShow video capture device(s). VBI-pin validation occurs when the live transport is opened."
                : OperatingSystem.IsMacOS()
                    ? "No August VGB100 was found. Check that the card is plugged in."
                    : OperatingSystem.IsLinux()
                        ? "No /dev/vbi* devices were found. Check the capture driver and device permissions."
                        : "No DirectShow video capture devices were reported by Windows.";
            refreshButton.IsEnabled = true;
            await LoadSelectedVbiDeviceAsync();
        }

        presetCombo.SelectionChanged += (_, _) => UpdateStartButton();
        asyncModeReadCheckBox.IsCheckedChanged += (_, _) =>
        {
            _sessionState.LinuxVbiAsyncModeRead = asyncModeReadCheckBox.IsChecked == true;
            SaveSessionState();
        };
        liveDeconvolutionCheckBox.IsCheckedChanged += (_, _) =>
            _liveDeconvolutionEnabled = liveDeconvolutionCheckBox.IsChecked == true;
        hostServerCheckBox.IsCheckedChanged += (_, _) =>
        {
            serverPort.IsEnabled = hostServerCheckBox.IsChecked == true;
            _sessionState.HostLiveVbiServer = hostServerCheckBox.IsChecked == true;
            SaveSessionState();
        };
        rawVbiStorageCombo.SelectionChanged += (_, _) =>
        {
            _sessionState.LiveRawVbiStorageMode = SelectedRawVbiStorage();
            SaveSessionState();
        };
        keepEmptyPacketsCheckBox.IsCheckedChanged += (_, _) =>
        {
            _sessionState.KeepEmptyLiveCapturePackets = keepEmptyPacketsCheckBox.IsChecked == true;
            SaveSessionState();
        };
        inputCombo.SelectionChanged += async (_, _) =>
        {
            if (OperatingSystem.IsLinux() && inputCombo.SelectedItem is not UsermodeVideoInput)
                RefreshStandardsForInput();
            else UpdateStartButton();
            await RestartPreviewAsync();
        };
        standardCombo.SelectionChanged += async (_, _) =>
        {
            UpdateStartButton();
            await RestartPreviewAsync();
        };
        interfaceCombo.SelectionChanged += async (_, _) =>
        {
            if (!suppressInterfaceSelection)
                await LoadSelectedVbiDeviceAsync();
        };
        refreshButton.Click += async (_, _) => await RefreshInterfacesAsync();
        cancelButton.Click += (_, _) => dialog.Close();
        useButton.Click += async (_, _) =>
        {
            if (presetCombo.SelectedItem is not CaptureCardPreset preset
                || interfaceCombo.SelectedItem is not LiveCaptureInterface captureInterface)
                return;
            LinuxV4l2Input? captureInput = inputCombo.SelectedItem as LinuxV4l2Input;
            LinuxV4l2Standard? captureStandard = standardCombo.SelectedItem as LinuxV4l2Standard;
            DirectShowVideoInput? directShowInput = inputCombo.SelectedItem as DirectShowVideoInput;
            DirectShowVideoStandard? directShowStandard = standardCombo.SelectedItem as DirectShowVideoStandard;
            UsermodeVideoInput? usermodeInput = inputCombo.SelectedItem as UsermodeVideoInput;
            UsermodeVideoStandard? usermodeStandard = standardCombo.SelectedItem as UsermodeVideoStandard;
            if (captureInterface.IsUsermodeVgb100)
            {
                if (usermodeInput is null || usermodeStandard is null) return;
            }
            else if (OperatingSystem.IsLinux() && (captureInput is null || captureStandard is null))
                return;
            else if (OperatingSystem.IsWindows() && (directShowInput is null || directShowStandard is null))
                return;
            LiveRawVbiStorage rawVbiStorage = SelectedRawVbiStorage();
            bool liveDeconvolution = liveDeconvolutionCheckBox.IsChecked == true;
            int? vbiServerPort = hostServerCheckBox.IsChecked == true
                ? (int)(serverPort.Value ?? VbiTcpServer.DefaultPort)
                : null;
            if (vbiServerPort is not null)
                _sessionState.LiveVbiServerPort = vbiServerPort;
            string? rawVbiDestination = null;
            if (rawVbiStorage == LiveRawVbiStorage.SpecificLocation)
            {
                rawVbiDestination = await PickLiveRawVbiDestinationAsync(dialog);
                if (rawVbiDestination is null) return;
            }
            if (!preset.IsAutoDetected)
                _sessionState.LastCaptureCardPresetName = preset.Name;
            _sessionState.VbiExtraRoll = (int)(extraRoll.Value ?? 0);
            SaveVbiTapeFormat(tapeFormat);
            SaveVbiDecodingMethod(decodingMethod);
            _sessionState.VbiEqualizeLineLevels = equalizeLineLevels.IsChecked == true;
            _sessionState.LastLiveCaptureInterface = captureInterface.Path;
            _sessionState.LastLiveCaptureInput = captureInput?.Index ?? directShowInput?.PinIndex
                ?? (usermodeInput is null ? null : (int)usermodeInput.Input);
            _sessionState.LastLiveCaptureStandard = captureStandard?.Id
                ?? (directShowStandard is null ? null : (ulong?)(int)directShowStandard.Value)
                ?? (usermodeStandard is null ? null : (ulong?)usermodeStandard.Standard);
            SaveSessionState();
            StopPreview();
            await linuxPreviewTask;
            dialog.Close();
            if (captureInterface.IsUsermodeVgb100)
                await StartLiveVbiCaptureAsync(
                    captureInterface, preset, null,
                    rawVbiStorage,
                    keepEmptyPacketsCheckBox.IsChecked == true,
                    null, null, null, null, vgb100Input: usermodeInput!.Input,
                    vgb100Standard: usermodeStandard!.Standard,
                    rawVbiDestination: rawVbiDestination,
                    liveDeconvolution: liveDeconvolution,
                    vbiServerPort: vbiServerPort);
            else if (OperatingSystem.IsLinux())
                await StartLiveVbiCaptureAsync(
                    captureInterface, preset, selectedVideoInterface,
                    rawVbiStorage,
                    keepEmptyPacketsCheckBox.IsChecked == true,
                    captureInput, captureStandard, null, null,
                    rawVbiDestination: rawVbiDestination,
                    liveDeconvolution: liveDeconvolution,
                    vbiServerPort: vbiServerPort);
            else if (OperatingSystem.IsWindows())
                await StartLiveVbiCaptureAsync(
                    captureInterface, preset, null,
                    rawVbiStorage,
                    keepEmptyPacketsCheckBox.IsChecked == true,
                    null, null, directShowInput, directShowStandard,
                    rawVbiDestination: rawVbiDestination,
                    liveDeconvolution: liveDeconvolution,
                    vbiServerPort: vbiServerPort);
        };

        dialog.Closed += (_, _) =>
        {
            StopPreview();
            ClearPreviewImage();
        };
        // Follow cards being plugged in or removed while the dialog is open.
        bool hotplugCheckRunning = false;
        var hotplugTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        hotplugTimer.Tick += async (_, _) =>
        {
            if (hotplugCheckRunning || !refreshButton.IsEnabled) return;
            hotplugCheckRunning = true;
            try
            {
                List<string> present = await Task.Run(DiscoverHotplugInterfacePaths);
                List<string> listed = (interfaceCombo.ItemsSource as IEnumerable<LiveCaptureInterface> ?? [])
                    .Where(item => item.IsUsermodeVgb100 || (OperatingSystem.IsLinux() && item.Kind == "Video4Linux VBI"))
                    .Select(item => item.Path)
                    .ToList();
                if (refreshButton.IsEnabled && !present.Order().SequenceEqual(listed.Order()))
                    await RefreshInterfacesAsync();
            }
            finally
            {
                hotplugCheckRunning = false;
            }
        };
        dialog.Closed += (_, _) => hotplugTimer.Stop();
        dialog.Opened += async (_, _) =>
        {
            await RefreshInterfacesAsync();
            hotplugTimer.Start();
        };
        await dialog.ShowDialog(this);
    }

    private static CaptureCardPreset CreateDriverDetectedPreset(
        string captureDeviceName,
        LiveVbiCaptureStream input)
    {
        int lineLength = input.SamplesPerLine;
        int fieldLines = Math.Max(input.FirstFieldLines, input.SecondFieldLines);
        return new CaptureCardPreset
        {
            Name = captureDeviceName,
            Chipset = OperatingSystem.IsWindows() ? "DirectShow driver" : "V4L2 driver",
            Interface = OperatingSystem.IsWindows() ? "DirectShow" : "V4L2",
            SampleRate = input.SamplingRate,
            LineLength = lineLength,
            LineStart = 0,
            LineStartEnd = Math.Clamp(lineLength, 1, 60),
            SampleType = "UInt8",
            FieldLines = fieldLines,
            FieldRangeStart = 0,
            FieldRangeEnd = fieldLines,
        };
    }

    private async Task StartLiveVbiCaptureAsync(
        LiveCaptureInterface captureInterface,
        CaptureCardPreset preset,
        string? videoInterfacePath,
        LiveRawVbiStorage rawVbiStorage,
        bool keepEmptyPackets,
        LinuxV4l2Input? linuxInput,
        LinuxV4l2Standard? linuxStandard,
        DirectShowVideoInput? directShowInput,
        DirectShowVideoStandard? directShowStandard,
        string? sourceFilePath = null,
        Vgb100Input? vgb100Input = null,
        Vgb100Standard vgb100Standard = Vgb100Standard.Pal,
        string? rawVbiDestination = null,
        bool liveDeconvolution = true,
        int? vbiServerPort = null)
    {
        bool networkMode = sourceFilePath?.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase) == true;
        bool fileMode = sourceFilePath is not null && !networkMode;
        LiveVbiCaptureStream? input = null;
        try
        {
            if (networkMode)
                input = await TcpVbiCaptureStream.ConnectAsync(sourceFilePath!, new VbiCaptureOptions(
                    preset.Name, preset.SampleRate, preset.LineLength, preset.LineStart,
                    preset.LineStartEnd, preset.SampleType == "UInt16", preset.FieldLines,
                    preset.FieldRangeStart, preset.FieldRangeEnd));
            else if (fileMode)
                input = new FileVbiCaptureStream(sourceFilePath!, new VbiCaptureOptions(
                    preset.Name, preset.SampleRate, preset.LineLength, preset.LineStart,
                    preset.LineStartEnd, preset.SampleType == "UInt16", preset.FieldLines,
                    preset.FieldRangeStart, preset.FieldRangeEnd));
            else if (captureInterface.IsUsermodeVgb100 && vgb100Input is { } usermodeInput)
            {
                Vgb100DeviceInfo device = Vgb100VbiCaptureStream.Enumerate()
                    .FirstOrDefault(info => info.Path == captureInterface.Path)
                    ?? throw new IOException($"{captureInterface.Name} is no longer connected.");
                bool enableUsermodeVideo = !(_sessionState.DisableLiveVbiVideoPreview ?? false);
                input = await Task.Run(() =>
                    Vgb100VbiCaptureStream.Open(device, usermodeInput, enableUsermodeVideo, vgb100Standard));
            }
            else if (OperatingSystem.IsLinux() && linuxInput is not null && linuxStandard is not null)
                input = new LinuxVbiCaptureStream(
                    captureInterface.Path, linuxInput.Index, linuxStandard.Id,
                    asyncModeRead: _sessionState.LinuxVbiAsyncModeRead);
            else if (OperatingSystem.IsWindows() && directShowInput is not null && directShowStandard is not null)
            {
                bool enableVideoPreview = !(_sessionState.DisableLiveVbiVideoPreview ?? false);
                try
                {
                    input = new WindowsDirectShowVbiCaptureStream(
                        captureInterface.Name, directShowInput, directShowStandard,
                        preset.LineLength, preset.FieldLines, enableVideoPreview);
                }
                catch when (!enableVideoPreview)
                {
                    // Another application may already own the video pin and its
                    // crossbar/decoder controls while leaving the VBI pin shareable.
                    // Retry without changing routing or TV standard; the existing
                    // application/device configuration remains in effect.
                    input = new WindowsDirectShowVbiCaptureStream(
                        captureInterface.Name, directShowInput, directShowStandard,
                        preset.LineLength, preset.FieldLines,
                        enableVideoPreview: false, configureInput: false);
                }
            }
            else
                throw new PlatformNotSupportedException("No live VBI transport is available for this platform.");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync(fileMode ? "Could not open VBI capture" : "Could not open live VBI capture", ex.Message);
            return;
        }

        // A TeletextRecoveReese VBI server describes its own capture format.
        if (input is TcpVbiCaptureStream { IsServerStream: true } serverStream)
        {
            VbiStreamDescription description = serverStream.Description;
            preset = new CaptureCardPreset
            {
                Name = description.PresetName,
                SampleRate = description.SampleRate,
                LineLength = description.SamplesPerLine,
                LineStart = description.LineStart,
                LineStartEnd = description.LineStartEnd,
                SampleType = description.IsUInt16 ? "UInt16" : "UInt8",
                FieldLines = description.FirstFieldLines,
                FieldRangeStart = 0,
                FieldRangeEnd = description.FirstFieldLines,
                StandardDeviationThreshold = description.StandardDeviationThreshold,
                SignalLevelThreshold = description.SignalLevelThreshold,
                CriFcRangeThreshold = description.CriFcRangeThreshold,
                CriFcConfidenceThreshold = description.CriFcConfidenceThreshold,
            };
        }

        await using (input)
        {
            bool usingAutoDetectedPreset = preset.IsAutoDetected;
            CaptureCardPreset resolvedPreset = usingAutoDetectedPreset
                ? CreateDriverDetectedPreset(captureInterface.Name, input)
                : preset;
            preset = resolvedPreset;
            var options = new VbiCaptureOptions(
                resolvedPreset.Name,
                fileMode ? preset.SampleRate : input.SamplingRate,
                input.SamplesPerLine,
                resolvedPreset.LineStart,
                resolvedPreset.LineStartEnd,
                IsUInt16: (fileMode || networkMode) && preset.SampleType == "UInt16",
                FieldLines: input.LinesPerFrame,
                FieldRangeStart: 0,
                FieldRangeEnd: input.LinesPerFrame,
                StandardDeviationThreshold: resolvedPreset.StandardDeviationThreshold,
                SignalLevelThreshold: resolvedPreset.SignalLevelThreshold,
                CriFcRangeThreshold: resolvedPreset.CriFcRangeThreshold,
                CriFcConfidenceThreshold: resolvedPreset.CriFcConfidenceThreshold,
                KeepEmptyPackets: keepEmptyPackets,
                ExtraRoll: _sessionState.VbiExtraRoll ?? 0,
                TapeFormat: _sessionState.VbiTapeFormat ?? VbiTapeFormat.Vhs,
                EqualizeLineLevels: _sessionState.VbiEqualizeLineLevels ?? false,
                DecodingMethod: _sessionState.VbiDecodingMethod ?? VbiDecodingMethod.PatternMatching);
            // Preview pixels use eight-bit levels; decoding retains the source precision.
            var previewOptions = options with { IsUInt16 = false };
            VbiTcpServer? vbiServer = null;
            if (vbiServerPort is { } port)
            {
                try
                {
                    vbiServer = VbiTcpServer.Start(port, new VbiStreamDescription(
                        resolvedPreset.Name, options.SampleRate, input.SamplesPerLine,
                        input.FirstFieldLines, input.SecondFieldLines, options.IsUInt16,
                        resolvedPreset.LineStart, resolvedPreset.LineStartEnd,
                        resolvedPreset.StandardDeviationThreshold, resolvedPreset.SignalLevelThreshold,
                        resolvedPreset.CriFcRangeThreshold, resolvedPreset.CriFcConfidenceThreshold));
                }
                catch (Exception ex)
                {
                    await ShowMessageAsync("Could not host VBI server", ex.Message);
                    return;
                }
            }
            using VbiTcpServer? vbiServerScope = vbiServer;
            string vbiServerAddresses = vbiServer is null
                ? string.Empty
                : string.Join(" / ", vbiServer.GetAddresses());
            string temporaryOutput = Path.Combine(
                Path.GetTempPath(), $"TeletextRecoveReese-live-{Guid.NewGuid():N}.t42");
            string? temporaryRawCapture = rawVbiStorage == LiveRawVbiStorage.TemporaryFile
                ? Path.Combine(
                    Path.GetTempPath(), $"TeletextRecoveReese-live-{Guid.NewGuid():N}.vbi")
                : null;
            string? storedRawCapture = rawVbiStorage == LiveRawVbiStorage.SpecificLocation
                ? rawVbiDestination
                : null;
            string? rawCapture = temporaryRawCapture ?? storedRawCapture;
            using var cancellation = new CancellationTokenSource();
            using var videoPreviewCancellation = new CancellationTokenSource();
            var phaseText = new TextBlock
            {
                Text = $"Opening {captureInterface.Name}…",
                TextWrapping = TextWrapping.Wrap,
            };
            var detailText = new TextBlock { Foreground = Brushes.LightGray };
            var timingText = new TextBlock { Foreground = Brushes.LightGray };
            var progressBar = new ProgressBar
            {
                Width = 500,
                HorizontalAlignment = HorizontalAlignment.Left,
                IsIndeterminate = true,
            };
            int rawPreviewSamples = Math.Min(
                input.SamplesPerLine,
                (int)Math.Ceiling(input.SamplingRate / 6_937_500.0 * 368)
                + Math.Max(preset.LineStartEnd, 0) + 300 + 32);
            int rawPreviewWidth = rawPreviewSamples;
            int rawPreviewHeight = Math.Max(
                input.FirstFieldLines, input.SecondFieldLines) * 10;
            var rawPreviewBitmap = new WriteableBitmap(
                new PixelSize(rawPreviewWidth, rawPreviewHeight),
                new Vector(96, 96),
                PixelFormats.Bgra8888,
                AlphaFormat.Premul);
            var rawPreviewImage = new Image
            {
                Source = rawPreviewBitmap,
                Width = 500,
                Height = 135,
                Stretch = Stretch.Fill,
            };
            var rawPreviewTitle = new TextBlock
            {
                Text = "Raw VBI input — sampled preview",
                FontWeight = FontWeight.SemiBold,
            };
            var rawPreviewFieldCombo = new ComboBox
            {
                Width = 95,
                ItemsSource = new[] { "Field 1", "Field 2" },
                SelectedIndex = 0,
                IsEnabled = input.SecondFieldLines > 0,
            };
            var rawPreviewHeader = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children = { rawPreviewTitle, rawPreviewFieldCombo },
            };
            Grid.SetColumn(rawPreviewFieldCombo, 1);
            var rawPreviewBorder = new Border
            {
                Background = Brushes.Black,
                BorderBrush = new SolidColorBrush(Color.Parse("#3f3f46")),
                BorderThickness = new Thickness(1),
                Child = rawPreviewImage,
            };
            var rawPreviewInfoText = new TextBlock
            {
                Text = "Waiting for the first raw VBI frame…",
                Foreground = Brushes.LightGray,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Height = 22,
            };
            const int videoPreviewWidth = 240;
            const int videoPreviewHeight = 180;
            bool disableVideoPreview = fileMode || networkMode || (_sessionState.DisableLiveVbiVideoPreview ?? false);
            var videoPreviewBitmap = new WriteableBitmap(
                new PixelSize(videoPreviewWidth, videoPreviewHeight),
                new Vector(96, 96),
                PixelFormats.Bgra8888,
                AlphaFormat.Premul);
            var videoPreviewImage = new Image
            {
                Source = videoPreviewBitmap,
                Width = videoPreviewWidth,
                Height = videoPreviewHeight,
                Stretch = Stretch.Uniform,
                IsVisible = !disableVideoPreview,
            };
            var videoPreviewDisabledText = new TextBlock
            {
                Text = "Live video preview is disabled in Options.",
                Foreground = Brushes.LightGray,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12),
                IsVisible = disableVideoPreview,
            };
            var videoPreviewContent = new Grid
            {
                Children = { videoPreviewImage, videoPreviewDisabledText },
            };
            var videoPreviewBorder = new Border
            {
                Width = 240,
                Height = 180,
                Background = Brushes.Black,
                BorderBrush = new SolidColorBrush(Color.Parse("#3f3f46")),
                BorderThickness = new Thickness(1),
                Child = videoPreviewContent,
            };
            var videoPreviewInfoText = new TextBlock
            {
                Text = disableVideoPreview
                    ? "Only the VBI interface is active; video preview was not opened."
                    : input is Vgb100VbiCaptureStream { VideoError: { } usermodeVideoError }
                    ? usermodeVideoError
                    : videoInterfacePath is null && input is not (WindowsDirectShowVbiCaptureStream or Vgb100VbiCaptureStream { VideoEnabled: true })
                    ? "No related video interface was found."
                    : "Waiting for the first raw YUV video frame…",
                Foreground = Brushes.LightGray,
                TextWrapping = TextWrapping.Wrap,
            };
            var showRawPreviewCheckBox = new CheckBox
            {
                Content = "Raw VBI preview (sampled, up to 10 fps)",
                IsChecked = _sessionState.ShowRawVbiPreview ?? true,
            };
            bool showRawPreview = showRawPreviewCheckBox.IsChecked == true;
            int rawPreviewEnabled = showRawPreview ? 1 : 0;
            var showVideoPreviewCheckBox = new CheckBox
            {
                Content = "Live video preview (real time)",
                IsChecked = !disableVideoPreview && (_sessionState.ShowVideoCapturePreview ?? true),
                IsEnabled = !disableVideoPreview
                            && (videoInterfacePath is not null
                                || input is WindowsDirectShowVbiCaptureStream or Vgb100VbiCaptureStream { VideoEnabled: true }),
            };
            int videoPreviewEnabled = showVideoPreviewCheckBox.IsChecked == true ? 1 : 0;
            var showLiveCheckBox = new CheckBox
            {
                Content = "Show deconvolved page",
                IsChecked = _sessionState.ShowLiveDeconvolvedPage ?? true,
            };
            var livePageLockTextBox = new TextBox
            {
                Width = 110,
                MaxLength = 3,
                PlaceholderText = "Page",
                IsEnabled = showLiveCheckBox.IsChecked == true,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(
                livePageLockTextBox,
                "Optional three-digit hexadecimal Teletext page, for example 100, 205 or 8FF");
            var showLiveControls = new StackPanel
            {
                Orientation = Orientation.Vertical,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Left,
                Children = { showLiveCheckBox, livePageLockTextBox },
            };
            var runDeconvolutionCheckBox = new CheckBox
            {
                Content = fileMode ? "Deconvolution (pause/resume)" : "Live deconvolution",
                IsChecked = liveDeconvolution,
            };
            var deconvolutionControl = new ToggleableDeconvolutionControl(
                liveDeconvolution, input.LinesPerFrame);
            int configuredNoTeletextTimeoutMinutes = Math.Clamp(
                _sessionState.LiveCaptureNoTeletextTimeoutMinutes ?? 5,
                1, 30);
            int? activeNoTeletextTimeoutMinutes =
                !fileMode && _sessionState.AutoStopLiveCaptureOnNoTeletext == true
                    ? configuredNoTeletextTimeoutMinutes
                    : null;
            long lastDecodedPacketCount = 0;
            long lastDecodedPacketTimestamp = Stopwatch.GetTimestamp();
            var liveNoTeletextTimeoutInput = new NumericUpDown
            {
                Width = 120,
                Minimum = 1,
                Maximum = 30,
                Increment = 1,
                Value = configuredNoTeletextTimeoutMinutes,
                IsEnabled = activeNoTeletextTimeoutMinutes is not null,
            };
            var liveAutoStopNoTeletextCheckBox = new CheckBox
            {
                Content = "Stop after no Teletext packets for",
                IsChecked = activeNoTeletextTimeoutMinutes is not null,
            };
            var liveAutoStopNoTeletextPanel = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    liveAutoStopNoTeletextCheckBox,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            liveNoTeletextTimeoutInput,
                            new TextBlock
                            {
                                Text = "minutes",
                                VerticalAlignment = VerticalAlignment.Center,
                            },
                        },
                    },
                },
            };
            ToolTip.SetTip(
                liveAutoStopNoTeletextPanel,
                "Can be enabled, disabled or changed while capture is running");
            var resetAllClockOffsetsButton = new Button
            {
                Content = "Reset all",
                Width = 105,
                IsEnabled = !VbiDeconvolutionEngine.UseLegacyFixedDetectionForTest,
            };
            var autoSearchStatus = new TextBlock
            {
                Text = VbiDeconvolutionEngine.UseLegacyFixedDetectionForTest
                    ? "Test mode: fixed 64 / 28 / 0.35 thresholds; line offsets are ignored."
                    : "Enable CRI start detection for each line that should be tracked.",
                Foreground = Brushes.Gray,
                TextWrapping = TextWrapping.Wrap,
            };
            const int clockBankSize = 5;
            int adjustableLineCount = input.FirstFieldLines;
            int clockBankCount = Math.Max(
                1, (adjustableLineCount + clockBankSize - 1) / clockBankSize);
            var clockBankCombo = new ComboBox
            {
                Width = 105,
                ItemsSource = Enumerable.Range(0, clockBankCount)
                    .Select(bank =>
                    {
                        int start = bank * clockBankSize;
                        int end = Math.Min(start + clockBankSize - 1, adjustableLineCount - 1);
                        return $"Lines {start + 1}–{end + 1}";
                    })
                    .ToArray(),
                SelectedIndex = 0,
            };
            var clockBankControls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { clockBankCombo, resetAllClockOffsetsButton },
            };
            Grid.SetColumn(clockBankControls, 1);
            var autoTrackLineCheckBoxes = new CheckBox[5];
            var autoEndFitCheckBoxes = new CheckBox[5];
            var decodeFirstFieldCheckBoxes = new CheckBox[5];
            var decodeSecondFieldCheckBoxes = new CheckBox[5];
            var clockOffsetValueTexts = new TextBlock[5];
            var clockOffsetRows = new Grid[5];
            var visibleClockLines = Enumerable.Repeat(-1, clockBankSize).ToArray();
            var lastDetectedClockStarts = Enumerable.Repeat(-1, input.LinesPerFrame).ToArray();
            var autoEndFitEnabled = new int[input.LinesPerFrame];
            var autoEndSpanHistories = Enumerable.Range(0, input.LinesPerFrame)
                .Select(_ => new Queue<double>())
                .ToArray();
            int autoTrackFirstFieldLineMask = 0;
            int autoTrackSecondFieldLineMask = 0;
            int selectedRawPreviewField = 0;
            int selectedClockBank = 0;
            bool updatingClockBank = false;
            var clockOffsetsPanel = new StackPanel
            {
                Width = 500,
                Spacing = 3,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "CRI tracking",
                                Foreground = Brushes.LightGray,
                                VerticalAlignment = VerticalAlignment.Center,
                            },
                            clockBankControls,
                        },
                    },
                    new TextBlock
                    {
                        Text = $"Preset thresholds: std-dev {preset.StandardDeviationThreshold:0.##} · signal {preset.SignalLevelThreshold:0.##} · CRI/FC range {preset.CriFcRangeThreshold:0.##} · confidence {preset.CriFcConfidenceThreshold:0.##}",
                        Foreground = Brushes.Gray,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    autoSearchStatus,
                },
            };
            clockOffsetsPanel.IsEnabled =
                !VbiDeconvolutionEngine.UseLegacyFixedDetectionForTest;
            for (int slot = 0; slot < clockBankSize; slot++)
            {
                int sliderSlot = slot;
                var valueText = new TextBlock
                {
                    Text = $"Line {sliderSlot + 1}: 0",
                    Width = 110,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    TextAlignment = TextAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                clockOffsetValueTexts[sliderSlot] = valueText;
                var autoTrackCheckBox = new CheckBox
                {
                    Content = "CRI start detection",
                    VerticalAlignment = VerticalAlignment.Center,
                };
                autoTrackLineCheckBoxes[sliderSlot] = autoTrackCheckBox;
                ToolTip.SetTip(
                    autoTrackCheckBox,
                    "Auto-detect this physical line in the currently selected field on every rendered VBI preview frame");
                var autoEndFitCheckBox = new CheckBox
                {
                    Content = "Auto end",
                    VerticalAlignment = VerticalAlignment.Center,
                };
                autoEndFitCheckBoxes[sliderSlot] = autoEndFitCheckBox;
                ToolTip.SetTip(
                    autoEndFitCheckBox,
                    "Automatically find the end of the VBI burst and linearly fit all 360 bits between the detected start and end");
                var decodeFirstFieldCheckBox = new CheckBox
                {
                    Content = $"D{sliderSlot + 1}",
                    IsChecked = true,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var decodeSecondFieldCheckBox = new CheckBox
                {
                    Content = $"D{sliderSlot + input.FirstFieldLines + 1}",
                    IsChecked = true,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                decodeFirstFieldCheckBoxes[sliderSlot] = decodeFirstFieldCheckBox;
                decodeSecondFieldCheckBoxes[sliderSlot] = decodeSecondFieldCheckBox;
                ToolTip.SetTip(
                    decodeFirstFieldCheckBox,
                    "Decode this physical VBI line from the first field");
                ToolTip.SetTip(
                    decodeSecondFieldCheckBox,
                    "Decode this physical VBI line from the second field");
                autoTrackCheckBox.IsCheckedChanged += (_, _) =>
                {
                    if (updatingClockBank) return;
                    int line = visibleClockLines[sliderSlot];
                    if (line < 0) return;
                    int bit = 1 << line;
                    int field = Volatile.Read(ref selectedRawPreviewField);
                    int physicalLine = field == 0
                        ? line
                        : line + input.FirstFieldLines;
                    if (field == 0)
                    {
                        int mask = Volatile.Read(ref autoTrackFirstFieldLineMask);
                        Volatile.Write(
                            ref autoTrackFirstFieldLineMask,
                            autoTrackCheckBox.IsChecked == true ? mask | bit : mask & ~bit);
                    }
                    else
                    {
                        int mask = Volatile.Read(ref autoTrackSecondFieldLineMask);
                        Volatile.Write(
                            ref autoTrackSecondFieldLineMask,
                            autoTrackCheckBox.IsChecked == true ? mask | bit : mask & ~bit);
                    }
                    if (autoTrackCheckBox.IsChecked != true)
                    {
                        deconvolutionControl.SetClockSearchOffset(physicalLine, 0);
                        if (physicalLine < lastDetectedClockStarts.Length)
                            Volatile.Write(ref lastDetectedClockStarts[physicalLine], -1);
                        valueText.Text = $"Line {physicalLine + 1}: 0";
                    }
                };
                autoEndFitCheckBox.IsCheckedChanged += (_, _) =>
                {
                    if (updatingClockBank) return;
                    int line = visibleClockLines[sliderSlot];
                    if (line < 0) return;
                    int physicalLine = Volatile.Read(ref selectedRawPreviewField) == 0
                        ? line
                        : line + input.FirstFieldLines;
                    if (physicalLine >= input.LinesPerFrame) return;
                    bool enabled = autoEndFitCheckBox.IsChecked == true;
                    Volatile.Write(
                        ref autoEndFitEnabled[physicalLine], enabled ? 1 : 0);
                    lock (autoEndSpanHistories[physicalLine])
                        autoEndSpanHistories[physicalLine].Clear();
                    if (enabled)
                    {
                        if (autoTrackCheckBox.IsChecked != true)
                            autoTrackCheckBox.IsChecked = true;
                        double nominalSpan = 360.0 * input.SamplingRate / 6_937_500.0;
                        deconvolutionControl.SetManualPacketSpanSamples(
                            physicalLine, nominalSpan);
                    }
                    else
                    {
                        deconvolutionControl.SetManualPacketSpanSamples(physicalLine, -1);
                    }
                };
                decodeFirstFieldCheckBox.IsCheckedChanged += (_, _) =>
                {
                    if (updatingClockBank) return;
                    int line = visibleClockLines[sliderSlot];
                    if (line < 0) return;
                    deconvolutionControl.SetLineDecodingEnabled(
                        line, decodeFirstFieldCheckBox.IsChecked == true);
                };
                decodeSecondFieldCheckBox.IsCheckedChanged += (_, _) =>
                {
                    if (updatingClockBank) return;
                    int line = visibleClockLines[sliderSlot];
                    if (line < 0) return;
                    int secondFieldLine = line + input.FirstFieldLines;
                    if (secondFieldLine < input.LinesPerFrame)
                        deconvolutionControl.SetLineDecodingEnabled(
                            secondFieldLine,
                            decodeSecondFieldCheckBox.IsChecked == true);
                };
                var row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"),
                    ColumnSpacing = 8,
                    Children =
                    {
                        valueText, autoTrackCheckBox, autoEndFitCheckBox,
                        decodeFirstFieldCheckBox, decodeSecondFieldCheckBox,
                    },
                };
                Grid.SetColumn(autoTrackCheckBox, 1);
                Grid.SetColumn(autoEndFitCheckBox, 2);
                Grid.SetColumn(decodeFirstFieldCheckBox, 3);
                Grid.SetColumn(decodeSecondFieldCheckBox, 4);
                clockOffsetRows[sliderSlot] = row;
                clockOffsetsPanel.Children.Add(row);
            }

            void UpdateClockBank()
            {
                updatingClockBank = true;
                try
                {
                    int bankStart = Math.Max(clockBankCombo.SelectedIndex, 0) * clockBankSize;
                    Volatile.Write(ref selectedClockBank, Math.Max(clockBankCombo.SelectedIndex, 0));
                    int selectedField = Volatile.Read(ref selectedRawPreviewField);
                    int trackedMask = selectedField == 0
                        ? Volatile.Read(ref autoTrackFirstFieldLineMask)
                        : Volatile.Read(ref autoTrackSecondFieldLineMask);
                    for (int slot = 0; slot < clockBankSize; slot++)
                    {
                        int line = bankStart + slot;
                        bool valid = line < adjustableLineCount;
                        visibleClockLines[slot] = valid ? line : -1;
                        clockOffsetRows[slot].IsEnabled = valid;
                        if (!valid)
                        {
                            clockOffsetValueTexts[slot].Text = "Unused";
                            autoTrackLineCheckBoxes[slot].IsChecked = false;
                            autoEndFitCheckBoxes[slot].IsChecked = false;
                            decodeFirstFieldCheckBoxes[slot].IsChecked = false;
                            decodeSecondFieldCheckBoxes[slot].IsChecked = false;
                            continue;
                        }

                        int physicalLine = selectedField == 0
                            ? line
                            : line + input.FirstFieldLines;
                        int offset = deconvolutionControl.GetClockSearchOffset(physicalLine);
                        clockOffsetValueTexts[slot].Text =
                            $"Line {physicalLine + 1}: {offset:+0;-0;0}";
                        autoTrackLineCheckBoxes[slot].IsChecked =
                            (trackedMask & (1 << line)) != 0;
                        autoEndFitCheckBoxes[slot].IsChecked =
                            Volatile.Read(ref autoEndFitEnabled[physicalLine]) != 0;
                        decodeFirstFieldCheckBoxes[slot].Content = $"D{line + 1}";
                        decodeFirstFieldCheckBoxes[slot].IsChecked =
                            deconvolutionControl.GetLineDecodingEnabled(line);
                        int secondFieldLine = line + input.FirstFieldLines;
                        bool secondFieldLineValid = secondFieldLine < input.LinesPerFrame;
                        decodeSecondFieldCheckBoxes[slot].Content =
                            secondFieldLineValid ? $"D{secondFieldLine + 1}" : "Unused";
                        decodeSecondFieldCheckBoxes[slot].IsEnabled = secondFieldLineValid;
                        decodeSecondFieldCheckBoxes[slot].IsChecked =
                            secondFieldLineValid
                            && deconvolutionControl.GetLineDecodingEnabled(secondFieldLine);
                    }
                }
                finally
                {
                    updatingClockBank = false;
                }
            }
            clockBankCombo.SelectionChanged += (_, _) => UpdateClockBank();
            UpdateClockBank();
            long fpsBaselineFrames = 0;
            long fpsBaselineTimestamp = Stopwatch.GetTimestamp();
            var stopButton = new Button
            {
                Content = fileMode ? "Abort" : "Stop capture",
                Width = 110,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            var dialog = new Window
            {
                Title = fileMode ? $"Deconvolving VBI capture — {captureInterface.Name}" : "Live VBI capture",
                Height = Math.Clamp(ClientSize.Height - 80, 520, 700),
                SizeToContent = SizeToContent.Width,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new Grid
                {
                    Width = 826,
                    RowDefinitions = new RowDefinitions("*,Auto"),
                    Children =
                    {
                        new ScrollViewer
                        {
                            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                            Content = new StackPanel
                            {
                                Width = 790,
                                Margin = new Thickness(18, 18, 18, 10),
                                Spacing = 12,
                                Children =
                                {
                                    new Grid
                                    {
                                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                                        ColumnSpacing = 14,
                                        Children =
                                        {
                                            new StackPanel
                                            {
                                                Spacing = 8,
                                                Children =
                                                {
                                                    rawPreviewHeader,
                                                    rawPreviewBorder,
                                                    rawPreviewInfoText,
                                                    clockOffsetsPanel,
                                                    phaseText,
                                                    progressBar,
                                                    detailText,
                                                    timingText,
                                                },
                                            },
                                            new StackPanel
                                            {
                                                [Grid.ColumnProperty] = 1,
                                                Width = 240,
                                                Spacing = 8,
                                                Children =
                                                {
                                                    new TextBlock
                                                    {
                                                        Text = "Video input",
                                                        IsVisible = !fileMode,
                                                        FontWeight = FontWeight.SemiBold,
                                                    },
                                                    videoPreviewBorder,
                                                    videoPreviewInfoText,
                                                    showRawPreviewCheckBox,
                                                    showVideoPreviewCheckBox,
                                                    runDeconvolutionCheckBox,
                                                    liveAutoStopNoTeletextPanel,
                                                    showLiveControls,
                                                },
                                            },
                                        },
                                    },
                                },
                            },
                        },
                        new Border
                        {
                            [Grid.RowProperty] = 1,
                            Padding = new Thickness(18, 8, 18, 12),
                            Child = stopButton,
                        },
                    },
                },
            };
            videoPreviewBorder.IsVisible = !fileMode && !networkMode;
            videoPreviewInfoText.IsVisible = !fileMode && !networkMode;
            showVideoPreviewCheckBox.IsVisible = !fileMode && !networkMode;
            liveAutoStopNoTeletextPanel.IsVisible = !fileMode;
            if (fileMode)
            {
                progressBar.IsIndeterminate = false;
                progressBar.Minimum = 0;
                progressBar.Maximum = 100;
                phaseText.Text = "Preparing file deconvolution…";
            }
            bool allowClose = false;
            bool autoStoppedForNoTeletext = false;
            bool rawPreviewActive = true;
            bool videoPreviewActive = true;
            var rawPreviewUpdates = new LatestUiPreview<Action>(render => render());
            var videoPreviewUpdates = new LatestUiPreview<Action>(render => render());
            long lastRawPreviewTimestamp = 0;
            long rawPreviewFrameNumber = 0;
            int rawPreviewHasFrame = 0;
            int rawPreviewWorkerBusy = 0;
            int videoSnapshotNumber = 0;
            int directShowVideoFramePending = 0;
            CancellationTokenSource? videoPreviewPipeCancellation = null;
            if (!disableVideoPreview && input is WindowsDirectShowVbiCaptureStream directShowCapture)
            {
                directShowCapture.TryAcquireVideoFrame = () =>
                    videoPreviewActive
                    && Volatile.Read(ref videoPreviewEnabled) != 0
                    && Interlocked.CompareExchange(ref directShowVideoFramePending, 1, 0) == 0;
                directShowCapture.ReleaseVideoFrame = () =>
                    Interlocked.Exchange(ref directShowVideoFramePending, 0);
                directShowCapture.VideoFrameCaptured = frame =>
                {
                    byte[] pixels = ScaleBgraFrame(
                        frame.Bgra, frame.Width, frame.Height, frame.Stride,
                        videoPreviewWidth, videoPreviewHeight);
                    int frameNumber = Interlocked.Increment(ref videoSnapshotNumber);
                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            if (!videoPreviewActive) return;
                            UpdateBgraBitmap(videoPreviewBitmap, pixels, videoPreviewWidth, videoPreviewHeight);
                            videoPreviewImage.InvalidateVisual();
                            videoPreviewInfoText.Text =
                                $"DirectShow live video · frame {frameNumber:N0} · {frame.Width}×{frame.Height}";
                        }
                        finally
                        {
                            Interlocked.Exchange(ref directShowVideoFramePending, 0);
                        }
                    }, DispatcherPriority.Render);
                };
            }
            if (!disableVideoPreview && input is Vgb100VbiCaptureStream { VideoEnabled: true } usermodeCapture)
            {
                usermodeCapture.TryAcquireVideoFrame = () =>
                    videoPreviewActive
                    && Volatile.Read(ref videoPreviewEnabled) != 0
                    && Interlocked.CompareExchange(ref directShowVideoFramePending, 1, 0) == 0;
                usermodeCapture.VideoFrameCaptured = frame =>
                {
                    byte[] pixels;
                    try
                    {
                        pixels = BuildVideoPreviewBgra(frame, videoPreviewWidth, videoPreviewHeight);
                    }
                    catch
                    {
                        Interlocked.Exchange(ref directShowVideoFramePending, 0);
                        throw;
                    }
                    int frameNumber = Interlocked.Increment(ref videoSnapshotNumber);
                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            if (!videoPreviewActive) return;
                            UpdateBgraBitmap(videoPreviewBitmap, pixels, videoPreviewWidth, videoPreviewHeight);
                            videoPreviewImage.InvalidateVisual();
                            videoPreviewInfoText.Text = usermodeCapture.VideoError
                                ?? $"VGB100 live video · frame {frameNumber:N0} · {frame.Width}×{frame.Height}";
                        }
                        finally
                        {
                            Interlocked.Exchange(ref directShowVideoFramePending, 0);
                        }
                    }, DispatcherPriority.Render);
                };
            }
            rawPreviewFieldCombo.SelectionChanged += (_, _) =>
            {
                Volatile.Write(
                    ref selectedRawPreviewField,
                    Math.Clamp(rawPreviewFieldCombo.SelectedIndex, 0, 1));
                Interlocked.Exchange(ref rawPreviewHasFrame, 0);
                Interlocked.Exchange(ref lastRawPreviewTimestamp, 0);
                UpdateClockBank();
            };
            byte[]? latestFileRawFrame = null;
            input.RawFrameCaptured = rawFrame =>
            {
                if (!rawPreviewActive) return;
                if (fileMode) Volatile.Write(ref latestFileRawFrame, rawFrame);
                int firstFieldTrackedMask =
                    Volatile.Read(ref autoTrackFirstFieldLineMask);
                int secondFieldTrackedMask =
                    Volatile.Read(ref autoTrackSecondFieldLineMask);
                bool liveUpdate = Volatile.Read(ref rawPreviewEnabled) != 0;
                bool renderPreview = liveUpdate || Volatile.Read(ref rawPreviewHasFrame) == 0;
                if (renderPreview)
                {
                    long now = Stopwatch.GetTimestamp();
                    long previous = Interlocked.Read(ref lastRawPreviewTimestamp);
                    const int rawPreviewMaximumFps = 10;
                    if (now - previous < Stopwatch.Frequency / rawPreviewMaximumFps
                        || Interlocked.CompareExchange(ref lastRawPreviewTimestamp, now, previous) != previous)
                        renderPreview = false;
                }
                bool periodicAutoSearch = renderPreview
                    && (firstFieldTrackedMask != 0 || secondFieldTrackedMask != 0);
                bool runAutoSearch = periodicAutoSearch;
                if (!renderPreview && !runAutoSearch) return;

                if (Interlocked.CompareExchange(ref rawPreviewWorkerBusy, 1, 0) != 0)
                    return;

                // LinuxVbiCaptureStream reuses its frame buffer. Copy it quickly,
                // then do all analysis and bitmap scaling away from the VBI reader.
                byte[] snapshot = (byte[])rawFrame.Clone();
                int previewField = Volatile.Read(ref selectedRawPreviewField);
                _ = Task.Run(() =>
                {
                    try
                    {
                        int previewFirstLine = previewField == 0
                            ? 0
                            : input.FirstFieldLines;
                        int previewLineCount = previewField == 0
                            ? input.FirstFieldLines
                            : input.SecondFieldLines;
                        var autoStartAcceptedThisFrame =
                            new bool[input.LinesPerFrame];
                        if (runAutoSearch)
                        {
                            var detectedUpdates = new List<(
                                int Field, int PhysicalLine, int Offset)>();
                            int rejectedJumps = 0;
                            DetectField(
                                field: 0,
                                firstLine: 0,
                                lineCount: input.FirstFieldLines,
                                firstFieldTrackedMask);
                            DetectField(
                                field: 1,
                                firstLine: input.FirstFieldLines,
                                lineCount: input.SecondFieldLines,
                                secondFieldTrackedMask);

                            void DetectField(
                                int field,
                                int firstLine,
                                int lineCount,
                                int trackedMask)
                            {
                                if (trackedMask == 0 || lineCount <= 0) return;
                                byte[] fieldFrame = firstLine == 0
                                    ? snapshot
                                    : snapshot.AsSpan(
                                        firstLine * input.SamplesPerLine,
                                        lineCount * input.SamplesPerLine).ToArray();
                                int?[] detectedOffsets =
                                    VbiDeconvolutionEngine.FindClockRunInOffsets(
                                        fieldFrame, previewOptions,
                                        Math.Min(lineCount, adjustableLineCount),
                                        maximumOffsetSamples: input.SamplesPerLine / 2,
                                        lineMask: trackedMask);
                                for (int line = 0; line < detectedOffsets.Length; line++)
                                {
                                    if ((trackedMask & (1 << line)) == 0) continue;
                                    if (detectedOffsets[line] is not int offset) continue;
                                    int physicalLine = firstLine + line;
                                    int detectedStart = preset.LineStart + offset;
                                    // Keep CRI tracking deliberately simple: a
                                    // slightly clipped negative start is valid,
                                    // but nothing in the latter half of the raw
                                    // line can be the clock run-in.
                                    bool accepted = detectedStart < input.SamplesPerLine / 2;
                                    if (!accepted)
                                    {
                                        rejectedJumps++;
                                        continue;
                                    }
                                    autoStartAcceptedThisFrame[physicalLine] = true;
                                    Volatile.Write(
                                        ref lastDetectedClockStarts[physicalLine],
                                        detectedStart);
                                    deconvolutionControl.SetClockSearchOffset(
                                        physicalLine, offset);
                                    detectedUpdates.Add((field, physicalLine, offset));
                                }
                            }
                            rawPreviewUpdates.Post(() =>
                            {
                                if (!rawPreviewActive) return;
                                UpdateClockBank();
                                int found = detectedUpdates.Count;
                                int searched =
                                    System.Numerics.BitOperations.PopCount(
                                        (uint)firstFieldTrackedMask)
                                    + System.Numerics.BitOperations.PopCount(
                                        (uint)secondFieldTrackedMask);
                                autoSearchStatus.Text =
                                    $"CRI tracking updated {found} of {searched} enabled physical VBI lines across both fields"
                                    + (rejectedJumps > 0
                                        ? $"; rejected {rejectedJumps} implausible jump(s)."
                                        : ".");
                            });
                        }

                        bool peakFitUpdated = false;
                        for (int physicalLine = 0;
                             physicalLine < input.LinesPerFrame;
                             physicalLine++)
                        {
                            double span = deconvolutionControl
                                .GetManualPacketSpanSamples(physicalLine);
                            if (span < 0) continue;

                            int start = Volatile.Read(
                                ref lastDetectedClockStarts[physicalLine]);
                            if (start < 0)
                                start = preset.LineStart
                                    + deconvolutionControl.GetClockSearchOffset(physicalLine);

                            if (Volatile.Read(
                                    ref autoEndFitEnabled[physicalLine]) != 0)
                            {
                                if (!autoStartAcceptedThisFrame[physicalLine])
                                    continue;
                                double nominalSpan = 360.0 * input.SamplingRate
                                    / 6_937_500.0;
                                if (!TryFindRawVbiBurstEnd(
                                        snapshot, input.SamplesPerLine,
                                        physicalLine, start, nominalSpan,
                                        preset.CriFcRangeThreshold,
                                        out double detectedEnd))
                                    continue;

                                double detectedSpan = detectedEnd - start;
                                Queue<double> history =
                                    autoEndSpanHistories[physicalLine];
                                double filteredSpan;
                                lock (history)
                                {
                                    history.Enqueue(detectedSpan);
                                    while (history.Count > 7) history.Dequeue();
                                    double[] ordered = history.Order().ToArray();
                                    filteredSpan = ordered[ordered.Length / 2];
                                }
                                filteredSpan = Math.Clamp(
                                    filteredSpan, 600.0,
                                    input.SamplesPerLine - 1.0);
                                deconvolutionControl.SetManualPacketSpanSamples(
                                    physicalLine, filteredSpan);
                                peakFitUpdated = true;
                                continue;
                            }
                        }
                        if (peakFitUpdated)
                            rawPreviewUpdates.Post(UpdateClockBank);

                        if (!renderPreview) return;
                        int[] clockSearchOffsets = Enumerable.Range(
                                previewFirstLine, previewLineCount)
                            .Select(deconvolutionControl.GetClockSearchOffset)
                            .ToArray();
                        double[] manualPacketSpanSamples = Enumerable.Range(
                                previewFirstLine, previewLineCount)
                            .Select(deconvolutionControl.GetManualPacketSpanSamples)
                            .ToArray();
                        // Lines switched off for decoding get no detection markers either.
                        int timingLineMask = 0;
                        for (int line = 0; line < Math.Min(previewLineCount, 32); line++)
                        {
                            if (deconvolutionControl.GetLineDecodingEnabled(previewFirstLine + line))
                                timingLineMask |= 1 << line;
                        }
                        byte[] timingFrame = previewFirstLine == 0
                            ? snapshot
                            : snapshot.AsSpan(
                                previewFirstLine * input.SamplesPerLine,
                                previewLineCount * input.SamplesPerLine).ToArray();
                        VbiLineTiming?[] lineTimings =
                            VbiDeconvolutionEngine.FindLineTimings(
                                timingFrame, previewOptions, clockSearchOffsets,
                                manualPacketSpanSamples,
                                previewLineCount, timingLineMask);
                        int[] detectedClockStarts = Enumerable.Range(0, previewLineCount)
                            .Select(line => lineTimings[line]?.StartSample ?? -1)
                            .ToArray();
                        int nominalPacketSamples = (int)Math.Round(
                            360.0 * input.SamplingRate / 6_937_500.0);
                        int[] detectedLineEnds = Enumerable.Range(0, previewLineCount)
                            .Select(line => lineTimings[line]?.EndSample ?? -1)
                            .ToArray();
                        int[] manualLineEndSamples = Enumerable.Range(0, previewLineCount)
                            .Select(line =>
                            {
                                double span = manualPacketSpanSamples[line];
                                if (span < 0) return -1;
                                int start = detectedClockStarts[line];
                                if (start < 0)
                                    start = preset.LineStart + clockSearchOffsets[line];
                                return (int)Math.Round(start + span);
                            })
                            .ToArray();
                        bool[] pllAdjustedLines = lineTimings
                            .Select(timing => timing?.PllAdjusted == true)
                            .ToArray();
                        int selectedBankStart = Volatile.Read(ref selectedClockBank)
                            * clockBankSize;
                        int selectedBankLineCount = Math.Min(
                            clockBankSize,
                            Math.Max(previewLineCount - selectedBankStart, 0));
                        byte[] pixels = BuildRawVbiPreview(
                            snapshot, input.SamplesPerLine,
                            previewFirstLine, previewLineCount,
                            rawPreviewSamples, rawPreviewWidth, rawPreviewHeight,
                            preset.LineStart, preset.LineStartEnd,
                            clockSearchOffsets,
                            detectedClockStarts,
                            detectedLineEnds,
                            pllAdjustedLines,
                            manualLineEndSamples,
                            selectedBankStart, selectedBankLineCount,
                            out byte minimumSample, out byte maximumSample);
                        long frameNumber = Interlocked.Increment(ref rawPreviewFrameNumber);
                        Volatile.Write(ref rawPreviewHasFrame, 1);
                        rawPreviewUpdates.Post(() =>
                        {
                            if (!rawPreviewActive) return;
                            try
                            {
                                UpdateBgraBitmap(rawPreviewBitmap, pixels, rawPreviewWidth, rawPreviewHeight);
                                rawPreviewImage.InvalidateVisual();
                                rawPreviewInfoText.Text =
                                    $"Frame {frameNumber:N0} · F{previewField + 1} · levels {minimumSample}–{maximumSample} · CRI {preset.LineStart}–{preset.LineStartEnd}"
                                    + (clockSearchOffsets.All(offset => offset == 0)
                                        ? string.Empty
                                        : " · adjusted")
                                    + (Volatile.Read(ref rawPreviewEnabled) == 0 ? " · paused" : string.Empty);
                            }
                            catch (Exception ex)
                            {
                                rawPreviewInfoText.Text = $"Raw VBI preview render failed: {ex.Message}";
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        rawPreviewUpdates.Post(() =>
                        {
                            if (!rawPreviewActive) return;
                            rawPreviewInfoText.Text = $"Raw VBI preview processing failed: {ex.Message}";
                        });
                    }
                    finally
                    {
                        Interlocked.Exchange(ref rawPreviewWorkerBusy, 0);
                    }
                });
            };
            // Re-analyse the frozen file frame while paused so field selection,
            // CRI tracking and endpoint changes are visible before decoding starts.
            var pausedFilePreviewTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100),
            };
            pausedFilePreviewTimer.Tick += (_, _) =>
            {
                if (fileMode && !deconvolutionControl.Enabled
                    && Volatile.Read(ref latestFileRawFrame) is { } frame)
                    input.RawFrameCaptured?.Invoke(frame);
            };
            if (fileMode)
            {
                dialog.Opened += (_, _) => pausedFilePreviewTimer.Start();
                dialog.Closed += (_, _) => pausedFilePreviewTimer.Stop();
            }
            resetAllClockOffsetsButton.Click += (_, _) =>
            {
                Volatile.Write(ref autoTrackFirstFieldLineMask, 0);
                Volatile.Write(ref autoTrackSecondFieldLineMask, 0);
                Array.Fill(lastDetectedClockStarts, -1);
                for (int line = 0; line < input.LinesPerFrame; line++)
                {
                    deconvolutionControl.SetClockSearchOffset(line, 0);
                    deconvolutionControl.SetManualPacketSpanSamples(line, -1);
                    Volatile.Write(ref autoEndFitEnabled[line], 0);
                    lock (autoEndSpanHistories[line])
                        autoEndSpanHistories[line].Clear();
                    deconvolutionControl.SetLineDecodingEnabled(line, true);
                }
                UpdateClockBank();
                autoSearchStatus.Text =
                    "All line offsets, CRI tracking and automatic endpoints were reset; decoding was enabled for every line.";
            };
            void StopVideoPreviewPipe()
            {
                CancellationTokenSource? pipe = Interlocked.Exchange(
                    ref videoPreviewPipeCancellation, null);
                if (pipe is null) return;
                try { pipe.Cancel(); } catch (ObjectDisposedException) { }
                pipe.Dispose();
            }
            void StartVideoPreviewPipe()
            {
                if (input is WindowsDirectShowVbiCaptureStream)
                {
                    videoPreviewInfoText.Text = "Waiting for the next DirectShow video frame…";
                    return;
                }
                if (videoInterfacePath is null || !videoPreviewActive
                    || videoPreviewCancellation.IsCancellationRequested)
                    return;

                StopVideoPreviewPipe();
                var pipe = CancellationTokenSource.CreateLinkedTokenSource(
                    videoPreviewCancellation.Token);
                CancellationToken pipeToken = pipe.Token;
                Interlocked.Exchange(ref videoPreviewPipeCancellation, pipe);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await LinuxVbiCaptureStream.CaptureVideoFramesAsync(
                            videoInterfacePath,
                            TimeSpan.Zero,
                            frame =>
                            {
                                byte[] pixels = BuildVideoPreviewBgra(
                                    frame, videoPreviewWidth, videoPreviewHeight);
                                int frameNumber = Interlocked.Increment(ref videoSnapshotNumber);
                                videoPreviewUpdates.Post(() =>
                                {
                                    if (!videoPreviewActive) return;
                                    try
                                    {
                                        UpdateBgraBitmap(
                                            videoPreviewBitmap, pixels,
                                            videoPreviewWidth, videoPreviewHeight);
                                        videoPreviewImage.InvalidateVisual();
                                        videoPreviewInfoText.Text =
                                            $"Video frame {frameNumber:N0} · {frame.Width}×{frame.Height} · {FourCc(frame.PixelFormat)} · {VideoFieldName(frame.Field)}"
                                            + (Volatile.Read(ref videoPreviewEnabled) == 0 ? " · paused" : string.Empty);
                                    }
                                    catch (Exception ex)
                                    {
                                        videoPreviewInfoText.Text = $"Video preview render failed: {ex.Message}";
                                    }
                                });

                                // When initially disabled, keep the requested first
                                // frozen frame and immediately close /dev/video.
                                return Volatile.Read(ref videoPreviewEnabled) != 0;
                            },
                            pipeToken,
                            inputIndex: linuxInput?.Index,
                            standardId: linuxStandard?.Id).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (pipeToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        videoPreviewUpdates.Post(() =>
                        {
                            if (videoPreviewActive && !pipeToken.IsCancellationRequested)
                                videoPreviewInfoText.Text = $"Video preview unavailable: {ex.Message}";
                        });
                    }
                    finally
                    {
                        if (ReferenceEquals(Interlocked.CompareExchange(
                                ref videoPreviewPipeCancellation, null, pipe), pipe))
                            pipe.Dispose();
                    }
                }, pipeToken);
            }
            void StopCapture()
            {
                cancellation.Cancel();
                videoPreviewCancellation.Cancel();
                StopVideoPreviewPipe();
                // Cancel the synchronous readiness wait and release the device.
                try { input.Dispose(); } catch { }
                stopButton.IsEnabled = false;
                phaseText.Text = fileMode ? "Aborting…" : "Stopping live capture…";
            }
            dialog.Closing += (_, args) =>
            {
                if (allowClose) return;
                args.Cancel = true;
                StopCapture();
            };
            stopButton.Click += (_, _) => StopCapture();
            showRawPreviewCheckBox.IsCheckedChanged += (_, _) =>
            {
                bool enabled = showRawPreviewCheckBox.IsChecked == true;
                Volatile.Write(ref rawPreviewEnabled, enabled ? 1 : 0);
                if (enabled)
                    rawPreviewInfoText.Text = rawPreviewInfoText.Text?.Replace(" · paused", string.Empty);
                else if (!string.IsNullOrWhiteSpace(rawPreviewInfoText.Text)
                         && !rawPreviewInfoText.Text.EndsWith(" · paused", StringComparison.Ordinal))
                    rawPreviewInfoText.Text += " · paused";
                _sessionState.ShowRawVbiPreview = enabled;
                SaveSessionState();
            };
            showVideoPreviewCheckBox.IsCheckedChanged += (_, _) =>
            {
                bool enabled = showVideoPreviewCheckBox.IsChecked == true;
                Volatile.Write(ref videoPreviewEnabled, enabled ? 1 : 0);
                if (enabled)
                {
                    videoPreviewInfoText.Text = videoPreviewInfoText.Text?.Replace(" · paused", string.Empty);
                    StartVideoPreviewPipe();
                }
                else
                {
                    if (videoPreviewImage.Source is not null
                        && !videoPreviewInfoText.Text.EndsWith(" · paused", StringComparison.Ordinal))
                        videoPreviewInfoText.Text += " · paused";
                    StopVideoPreviewPipe();
                }
                _sessionState.ShowVideoCapturePreview = enabled;
                SaveSessionState();
            };
            runDeconvolutionCheckBox.IsCheckedChanged += (_, _) =>
            {
                // This controls only CPU/OpenCL work. Video preview has its own
                // independent pipe controlled by showVideoPreviewCheckBox.
                deconvolutionControl.Enabled = runDeconvolutionCheckBox.IsChecked == true;
                if (fileMode)
                    phaseText.Text = deconvolutionControl.Enabled
                        ? "Deconvolving file…"
                        : "File deconvolution paused";
                lastDecodedPacketTimestamp = Stopwatch.GetTimestamp();
                Interlocked.Exchange(ref fpsBaselineFrames, input.CapturedFrames);
                Interlocked.Exchange(ref fpsBaselineTimestamp, Stopwatch.GetTimestamp());
            };
            liveAutoStopNoTeletextCheckBox.IsCheckedChanged += (_, _) =>
            {
                bool enabled = liveAutoStopNoTeletextCheckBox.IsChecked == true;
                configuredNoTeletextTimeoutMinutes = Math.Clamp(
                    (int)(liveNoTeletextTimeoutInput.Value ?? 5), 1, 30);
                activeNoTeletextTimeoutMinutes = enabled
                    ? configuredNoTeletextTimeoutMinutes
                    : null;
                liveNoTeletextTimeoutInput.IsEnabled = enabled;
                lastDecodedPacketTimestamp = Stopwatch.GetTimestamp();
                _sessionState.AutoStopLiveCaptureOnNoTeletext = enabled;
                _sessionState.LiveCaptureNoTeletextTimeoutMinutes =
                    configuredNoTeletextTimeoutMinutes;
                SaveSessionState();
            };
            liveNoTeletextTimeoutInput.ValueChanged += (_, _) =>
            {
                configuredNoTeletextTimeoutMinutes = Math.Clamp(
                    (int)(liveNoTeletextTimeoutInput.Value ?? 5), 1, 30);
                if (liveAutoStopNoTeletextCheckBox.IsChecked == true)
                    activeNoTeletextTimeoutMinutes = configuredNoTeletextTimeoutMinutes;
                lastDecodedPacketTimestamp = Stopwatch.GetTimestamp();
                _sessionState.LiveCaptureNoTeletextTimeoutMinutes =
                    configuredNoTeletextTimeoutMinutes;
                SaveSessionState();
            };
            dialog.Closed += (_, _) =>
            {
                rawPreviewActive = false;
                videoPreviewActive = false;
                rawPreviewUpdates.Clear();
                videoPreviewUpdates.Clear();
                videoPreviewCancellation.Cancel();
                StopVideoPreviewPipe();
                input.RawFrameCaptured = null;
                if (input is WindowsDirectShowVbiCaptureStream directShowCapture)
                {
                    directShowCapture.TryAcquireVideoFrame = null;
                    directShowCapture.ReleaseVideoFrame = null;
                    directShowCapture.VideoFrameCaptured = null;
                }
                if (input is Vgb100VbiCaptureStream usermodeCapture)
                {
                    usermodeCapture.TryAcquireVideoFrame = null;
                    usermodeCapture.VideoFrameCaptured = null;
                }
                rawPreviewBitmap.Dispose();
                videoPreviewImage.Source = null;
                videoPreviewBitmap.Dispose();
            };

            if (!disableVideoPreview
                && (videoInterfacePath is not null || input is WindowsDirectShowVbiCaptureStream))
                StartVideoPreviewPipe();

            ResetLiveCaptureDateUi();

            PageAssembler? liveAssembler = null;
            int livePacketIndex = 0;
            TeletextPage? lockedLivePage = null;
            string activeLivePageLock = string.Empty;
            bool TryGetLockedLivePage(out int magazine, out int pageNumber)
            {
                magazine = 0;
                pageNumber = 0;
                string text = livePageLockTextBox.Text?.Trim() ?? string.Empty;
                return text.Length == 3
                    && text[0] is >= '1' and <= '8'
                    && int.TryParse(
                        text.AsSpan(1), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out pageNumber)
                    && (magazine = text[0] - '0') is >= 1 and <= 8;
            }
            static TeletextPage CreateWaitingPageDisplay(
                TeletextPage body,
                TeletextPage header,
                int lockedMagazine,
                int lockedPageNumber)
            {
                var display = new TeletextPage
                {
                    Magazine = lockedMagazine,
                    PageNumber = lockedPageNumber,
                    SubPage = body.SubPage,
                    NationalOption = body.NationalOption,
                    NationalOptionOverride = body.NationalOptionOverride,
                    SecondaryNationalOptionOverride = body.SecondaryNationalOptionOverride,
                    DefaultCharacterSetDesignation = body.DefaultCharacterSetDesignation,
                    SecondaryCharacterSetDesignation = body.SecondaryCharacterSetDesignation,
                    Newsflash = body.Newsflash,
                    Subtitle = body.Subtitle,
                    Suppress = body.Suppress,
                };
                for (int row = 0; row < 25; row++)
                {
                    display.RawRows[row] = body.RawRows[row];
                    display.RawRowPacketIndices[row] =
                        body.RawRowPacketIndices[row];
                    for (int column = 0; column < 40; column++)
                        display.Grid[column, row] = body.Grid[column, row];
                }

                // Columns 0-7 are reserved for receiver-generated information.
                // Keep the broadcaster's live service header (columns 8-39)
                // untouched and place the requested page at receiver position 3.
                for (int column = 8; column < 40; column++)
                    display.Grid[column, 0] = header.Grid[column, 0];
                string requested = $"P{lockedMagazine}{lockedPageNumber:X2}";
                const int requestedPageColumn = 2;
                for (int index = 0; index < requested.Length; index++)
                {
                    Cell cell = display.Grid[requestedPageColumn + index, 0];
                    cell.Character = requested[index];
                    cell.EnhancementText = null;
                    cell.IsMosaic = false;
                    cell.MosaicPattern = 0;
                    cell.MosaicHeld = false;
                    cell.HoldMosaics = false;
                    cell.Conceal = false;
                    display.Grid[requestedPageColumn + index, 0] = cell;
                }
                return display;
            }
            void InitializeLivePreview()
            {
                if (liveAssembler is not null) return;
                _store.Clear();
                _broadcastPackets.Clear();
                ResetBroadcastSampleRange();
                ClearBroadcastPane();
                _broadcastFileOpen = true;
                BroadcastPaneGrid.IsVisible = true;
                SquashGrid.IsActive = false;
                BroadcastInfoText.Text = $"Live VBI — {captureInterface.Name}";
                BroadcastFilePathText.Text = $"{captureInterface.Path} — live capture";
                UpdateWorkspacePaneVisibility();
                // Pane layout may activate a broadcast-only grid, so disable it
                // afterwards. The pane is a monitor rather than an editor while
                // capture is running.
                BroadcastGrid.IsActive = false;
                BroadcastGrid.ClearSelection();
                SquashGrid.IsActive = false;
                LiveCaptureDateText.IsVisible = true;
                UpdateBroadcastVersionButtons();
                UpdateG0SubsetMenuChecks();
                FitWindowToContent();
                liveAssembler = new PageAssembler(_store, decodeEnhancements: false);
            }
            DateOnly? lastLiveDatePacket = null;
            string? lastLiveHeaderDate = null;
            var liveHeaderCharacters = new char[32];
            void UpdateLiveCaptureDateFromMatchingPackets()
            {
                if (lastLiveDatePacket is not { } packetDate
                    || !TryParseHeaderDayMonth(lastLiveHeaderDate, out int day, out int month)
                    || packetDate.Day != day
                    || packetDate.Month != month)
                    return;

                // The header supplies the broadcast's DD.MM, while 8/30 Format 1
                // supplies the year. Require an exact day/month match so an
                // unrelated but plausible decoded date never changes the display.
                SetLiveCaptureDate(new DateOnly(packetDate.Year, month, day));
            }
            var packetReporter = new ToggleablePacketProgress(
                true,
                packets =>
                {
                    foreach (byte[] packet in packets)
                    {
                        if (BroadcastServiceData.TryDecodeFormat1Date(packet, out DateOnly date))
                        {
                            lastLiveDatePacket = date;
                            UpdateLiveCaptureDateFromMatchingPackets();
                        }

                        if (TryDecodePacketAddress(packet, out _, out int row)
                            && row == 0)
                        {
                            Span<char> header = liveHeaderCharacters;
                            for (int index = 0; index < header.Length; index++)
                            {
                                char value = (char)(packet[10 + index] & 0x7F);
                                header[index] = value <= 0x1F
                                    ? ' '
                                    : value <= '~' ? value : '\0';
                            }
                            if (TryReadHeaderDate(header, out string headerDate))
                            {
                                lastLiveHeaderDate = headerDate;
                                UpdateLiveCaptureDateFromMatchingPackets();
                            }
                        }
                    }

                    if (showLiveCheckBox.IsChecked != true) return;
                    if (liveAssembler is null) InitializeLivePreview();
                    TeletextPage? latestPage = null;
                    TeletextPage? latestHeaderPage = null;
                    string lockText = livePageLockTextBox.Text?.Trim()
                        .ToUpperInvariant() ?? string.Empty;
                    bool pageLocked = lockText.Length > 0;
                    bool validPageLock = TryGetLockedLivePage(
                        out int lockedMagazine,
                        out int lockedPageNumber);
                    if (!string.Equals(
                            activeLivePageLock, lockText,
                            StringComparison.Ordinal))
                    {
                        activeLivePageLock = lockText;
                        lockedLivePage = null;
                    }
                    foreach (byte[] packet in packets)
                    {
                        // DeconvolveAsync already writes the complete decoded stream
                        // to its temporary .t42 file. Do not duplicate that growing
                        // stream in memory merely to drive the expendable live view.
                        liveAssembler!.Feed(packet, livePacketIndex++);
                        latestHeaderPage =
                            liveAssembler.LastUpdatedPage ?? latestHeaderPage;
                        TeletextPage? finalized = liveAssembler.LastFinalizedPage;
                        // Repeated headers and FF filler pages must not replace
                        // the last received body with an empty preview.
                        if (finalized is null || !HasPreviewBody(finalized)) continue;
                        if (!pageLocked)
                            latestPage = finalized;
                        else if (validPageLock
                                 && finalized.Magazine == lockedMagazine
                                 && finalized.PageNumber == lockedPageNumber)
                            lockedLivePage = finalized;
                    }
                    // The live pane is only a monitor. PageStore normally preserves
                    // every completed page version for later recovery work, which
                    // makes an unbounded live capture retain thousands of full page
                    // grids. The decoded packet stream remains the source of truth;
                    // retain only pages referenced by the current preview/lock.
                    _store.Clear();
                    _broadcastEnhancementsScanned.Clear();
                    _broadcastFastextScanned.Clear();
                    if (pageLocked)
                    {
                        if (!validPageLock || latestHeaderPage is null) return;
                        TeletextPage body = lockedLivePage
                            ?? BroadcastGrid.Page
                            ?? new TeletextPage
                            {
                                Magazine = lockedMagazine,
                                PageNumber = lockedPageNumber,
                            };
                        if (lockedLivePage is not null)
                            ApplyFileG0SubsetToPage(lockedLivePage);
                        BroadcastGrid.Page = CreateWaitingPageDisplay(
                            body, latestHeaderPage,
                            lockedMagazine, lockedPageNumber);
                        UpdateFastextToolbars();
                        BroadcastGrid.InvalidateVisual();
                        return;
                    }
                    if (latestPage is null) return;
                    ApplyFileG0SubsetToPage(latestPage);
                    BroadcastGrid.Page = latestPage;
                    UpdateFastextToolbars();
                    BroadcastGrid.InvalidateVisual();
                });
            if (showLiveCheckBox.IsChecked == true) InitializeLivePreview();
            showLiveCheckBox.IsCheckedChanged += (_, _) =>
            {
                bool enabled = showLiveCheckBox.IsChecked == true;
                if (enabled && liveAssembler is null)
                {
                    liveAssembler = null;
                    livePacketIndex = 0;
                    InitializeLivePreview();
                }
                livePageLockTextBox.IsEnabled = enabled;
                _sessionState.ShowLiveDeconvolvedPage = enabled;
                SaveSessionState();
            };

            var elapsed = Stopwatch.StartNew();
            VbiDeconvolutionProgress lastProgress = default;
            var reporter = new Progress<VbiDeconvolutionProgress>(value =>
            {
                lastProgress = value;
                if (value.PacketsWritten > lastDecodedPacketCount)
                {
                    lastDecodedPacketCount = value.PacketsWritten;
                    lastDecodedPacketTimestamp = Stopwatch.GetTimestamp();
                }
                else if (!deconvolutionControl.Enabled)
                {
                    // Decoded-packet silence cannot be measured while decoding is
                    // paused. Restart the timeout when deconvolution resumes.
                    lastDecodedPacketTimestamp = Stopwatch.GetTimestamp();
                }

                TimeSpan noTeletextElapsed =
                    Stopwatch.GetElapsedTime(lastDecodedPacketTimestamp);
                if (!autoStoppedForNoTeletext
                    && activeNoTeletextTimeoutMinutes is { } timeoutMinutes
                    && deconvolutionControl.Enabled
                    && noTeletextElapsed >= TimeSpan.FromMinutes(timeoutMinutes))
                {
                    autoStoppedForNoTeletext = true;
                    StopCapture();
                    phaseText.Text =
                        $"No Teletext packets for {timeoutMinutes} "
                        + (timeoutMinutes == 1 ? "minute" : "minutes")
                        + " — stopping capture…";
                }

                long baselineFrames = Interlocked.Read(ref fpsBaselineFrames);
                long baselineTimestamp = Interlocked.Read(ref fpsBaselineTimestamp);
                double fpsElapsedSeconds = Stopwatch.GetElapsedTime(baselineTimestamp).TotalSeconds;
                double captureFps = fpsElapsedSeconds > 0
                    ? (input.CapturedFrames - baselineFrames) / fpsElapsedSeconds
                    : 0;
                if (!autoStoppedForNoTeletext)
                {
                    phaseText.Text = fileMode
                        ? deconvolutionControl.Enabled
                            ? $"Deconvolving file — {value.Percent:0.0}%"
                            : "File deconvolution paused"
                        : deconvolutionControl.Enabled
                        ? $"Live deconvolution — {captureFps:0.0} fps"
                        : $"Capture only — {captureFps:0.0} fps";
                }
                if (fileMode) progressBar.Value = value.Percent;
                string headerDiagnostics = liveAssembler is null
                    ? "Headers waiting…"
                    : $"Headers {liveAssembler.HeaderPacketsAccepted:N0} ok / {liveAssembler.HeaderPacketsRejected:N0} rejected   " +
                      $"MRAG rejected {liveAssembler.AddressPacketsRejected:N0}   " +
                      $"Orphan rows {liveAssembler.OrphanedBodyRows:N0}   Repeated rows {liveAssembler.RepeatedBodyRows:N0}";
                detailText.Text =
                    $"Frames {value.ProcessedLines / Math.Max(input.LinesPerFrame, 1):N0}   Lines {value.ProcessedLines:N0}   Teletext {value.TeletextLines:N0}   Packets {value.PacketsWritten:N0}\n" +
                    headerDiagnostics;
                string autoStopStatus = activeNoTeletextTimeoutMinutes is { } configuredMinutes
                    ? deconvolutionControl.Enabled
                        ? $"   No-data auto-stop in {FormatVbiDuration(TimeSpan.FromTicks(Math.Max(0, (TimeSpan.FromMinutes(configuredMinutes) - noTeletextElapsed).Ticks)))}"
                        : "   No-data auto-stop paused"
                    : string.Empty;
                timingText.Text = $"Elapsed {FormatVbiDuration(elapsed.Elapsed)}   Device {input.SamplingRate:N0} Hz · {input.SamplesPerLine} samples/line · {input.LinesPerFrame} lines/frame{autoStopStatus}";
                if (vbiServer is not null)
                {
                    int receivers = vbiServer.ClientCount;
                    timingText.Text += $"\nServing VBI on {vbiServerAddresses} · {receivers} receiver{(receivers == 1 ? "" : "s")}";
                }
            });
            Exception? failure = null;
            // A TCP VBI sender (Oxide RF) receives each changed header row back as
            // an image, tagged with its VBI frame, to show or burn in the clock.
            // Live options carry a whole frame (both fields) in FieldLines.
            await using TeletextHeaderReturn? headerReturn = input is TcpVbiCaptureStream { IsServerStream: false } tcpInput
                ? new TeletextHeaderReturn(this, tcpInput, options.FieldLines)
                : null;
            _ = Task.Run(async () =>
            {
                try
                {
                    await using var output = new FileStream(
                        temporaryOutput, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 1024 * 1024,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (rawCapture is null)
                    {
                        Stream source = vbiServer is null ? input : new RecordingReadStream(input, vbiServer);
                        await VbiDeconvolutionEngine.DeconvolveAsync(
                            source, output, options, reporter, packetReporter,
                            cancellation.Token, deconvolutionControl, headerReturn);
                    }
                    else
                    {
                        // The file picker already confirmed replacing a chosen file.
                        await using var rawOutput = new FileStream(
                            rawCapture,
                            storedRawCapture is null ? FileMode.CreateNew : FileMode.Create,
                            FileAccess.Write,
                            FileShare.None, 1024 * 1024,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        var recordingInput = vbiServer is null
                            ? new RecordingReadStream(input, rawOutput)
                            : new RecordingReadStream(input, rawOutput, vbiServer);
                        await VbiDeconvolutionEngine.DeconvolveAsync(
                            recordingInput, output, options, reporter, packetReporter,
                            cancellation.Token, deconvolutionControl, headerReturn);
                    }
                }
                catch (Exception ex) { failure = ex; }
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    allowClose = true;
                    dialog.Close();
                });
            });
            await dialog.ShowDialog(this);
            // Receivers see the end of the stream as soon as capture stops.
            vbiServer?.Dispose();

            // Pages assembled for the live monitor are deliberately temporary.
            // Leave the editor empty after capture; the decoded stream below is
            // the only path that may populate it again.
            packetReporter.Enabled = false;
            liveAssembler = null;
            _store.Clear();
            _broadcastPackets.Clear();
            ResetBroadcastSampleRange();
            ClearBroadcastPane();
            LiveCaptureDateText.IsVisible = false;
            _lastLiveCaptureDate = null;
            UpdateBroadcastVersionButtons();
            BroadcastInfoText.Text = "Full broadcast";
            BroadcastFilePathText.Text = FormatFileFooter(null, 0);
            if (_squashFileOpen)
            {
                SquashGrid.IsActive = true;
                BroadcastGrid.IsActive = false;
            }
            else
            {
                SquashGrid.IsActive = false;
                BroadcastGrid.IsActive = true;
            }
            UpdateWorkspacePaneVisibility();
            UpdateWindowAndPaneTitles();
            FitWindowToContent();

            try
            {
                // A line-aware file also contains all-zero positional slots, so
                // its byte length is not the number of recovered Teletext packets.
                long packetCount = lastProgress.PacketsWritten;
                if (usingAutoDetectedPreset && packetCount > 0
                    && await OfferDriverDetectedPresetAsync(packetCount))
                {
                    _sessionState.CustomCaptureCardPresets ??= new List<CaptureCardPreset>();
                    CaptureCardPreset? savedPreset = await ShowNewCaptureCardPresetAsync(
                        this,
                        BuiltInCaptureCardPresets
                            .Concat(_sessionState.CustomCaptureCardPresets)
                            .ToList(),
                        preset);
                    if (savedPreset is not null)
                    {
                        _sessionState.CustomCaptureCardPresets.Add(savedPreset);
                        _sessionState.LastCaptureCardPresetName = savedPreset.Name;
                        SaveSessionState();
                    }
                }
                LiveCaptureCompletionChoice completionChoice = fileMode
                    ? cancellation.IsCancellationRequested
                        ? packetCount > 0 && await ConfirmOpenPartialVbiAsync(packetCount)
                            ? LiveCaptureCompletionChoice.OpenDecoded
                            : LiveCaptureCompletionChoice.Discard
                        : LiveCaptureCompletionChoice.OpenDecoded
                    : await ShowLiveCaptureCompletionDialogAsync(
                        temporaryRawCapture, storedRawCapture, packetCount,
                        autoStoppedForNoTeletext ? activeNoTeletextTimeoutMinutes : null);
                if (completionChoice == LiveCaptureCompletionChoice.Discard)
                    return;

                if (failure is not null
                    && failure is not OperationCanceledException
                    && !cancellation.IsCancellationRequested)
                {
                    await ShowMessageAsync(fileMode ? "VBI deconvolution failed" : "Live VBI capture failed", failure.Message);
                    return;
                }
                if (packetCount <= 0)
                {
                    await ShowMessageAsync(fileMode ? "VBI deconvolution" : "Live VBI capture", "No Teletext packets were recovered. Check the capture-card preset and input format.");
                    return;
                }

                // Open first as an untitled full broadcast. Saving afterwards only
                // assigns a path to this already-open document.
                SquashGrid.IsActive = false;
                SquashGrid.ClearSelection();
                BroadcastGrid.IsActive = true;
                await using (var decoded = File.OpenRead(temporaryOutput))
                    await LoadBroadcastStreamAsync(decoded, filePath: null);
                _sessionState.BroadcastFilePath = null;
                UpdateWindowAndPaneTitles();
                SaveSessionState();

                if (fileMode)
                    await SaveOpenedLiveDecodedCaptureAsync(temporaryOutput, sourceFilePath);
                else if (await ConfirmSaveLiveDecodedCaptureAsync(packetCount))
                    await SaveOpenedLiveDecodedCaptureAsync(temporaryOutput);
            }
            finally
            {
                try { if (File.Exists(temporaryOutput)) File.Delete(temporaryOutput); } catch { }
                try
                {
                    if (temporaryRawCapture is not null && File.Exists(temporaryRawCapture))
                        File.Delete(temporaryRawCapture);
                    // Do not leave an empty file behind when capture never delivered samples.
                    if (storedRawCapture is not null && File.Exists(storedRawCapture)
                        && new FileInfo(storedRawCapture).Length == 0)
                        File.Delete(storedRawCapture);
                }
                catch { }
            }
        }
    }

    private async Task<List<LiveCaptureInterface>> DiscoverLiveCaptureInterfacesAsync()
    {
        var interfaces = new List<LiveCaptureInterface>();
        if (OperatingSystem.IsLinux())
        {
            interfaces.AddRange(DiscoverDeviceFiles(["vbi*"], "Video4Linux VBI"));
        }
        else if (OperatingSystem.IsWindows())
        {
            try
            {
                IReadOnlyList<string> names = await Task.Run(WindowsDirectShowCapture.DiscoverDeviceNames);
                interfaces.AddRange(names.Select(name => new LiveCaptureInterface(name, name, "DirectShow")));
            }
            catch
            {
                // DirectShow discovery failure must not hide usermode devices.
            }
        }

        try
        {
            IReadOnlyList<Vgb100DeviceInfo> devices = await Task.Run(Vgb100VbiCaptureStream.Enumerate);
            interfaces.AddRange(devices.Select(device => new LiveCaptureInterface(
                UsermodeInterfaceName(device, devices.Count > 1), device.Path, UsermodeVgb100Kind)));
        }
        catch
        {
            // libusb is optional; without it only the platform transports are listed.
        }
        return interfaces;
    }

    private static string UsermodeInterfaceName(Vgb100DeviceInfo device, bool showLocation)
    {
        string name = device.Revision == Vgb100Device.SupportedRevision
            ? "August VGB100 (usermode)"
            : $"August VGB100 rev {device.Revision >> 8:x}.{device.Revision & 0xff:x2} (usermode, untested)";
        return showLocation ? $"{name} · USB {device.Bus}-{device.Address}" : name;
    }

    /// <summary>Paths of the hot-pluggable interfaces, to notice a card being added or removed.</summary>
    private static List<string> DiscoverHotplugInterfacePaths()
    {
        var paths = new List<string>();
        if (OperatingSystem.IsLinux())
            paths.AddRange(DiscoverDeviceFiles(["vbi*"], "Video4Linux VBI").Select(item => item.Path));
        try
        {
            paths.AddRange(Vgb100VbiCaptureStream.Enumerate().Select(device => device.Path));
        }
        catch
        {
            // libusb is optional.
        }
        return paths;
    }

    private static string? FindRelatedLinuxVideoInterface(string busInfo)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(busInfo)) return null;
        IEnumerable<string> paths;
        try
        {
            paths = Directory.EnumerateFiles("/dev", "video*", SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
        }
        catch
        {
            return null;
        }

        foreach (string path in paths)
        {
            try
            {
                LinuxV4l2DeviceIdentity identity = LinuxVbiCaptureStream.QueryIdentity(path);
                if ((identity.DeviceCapabilities & 0x00000001) != 0
                    && string.Equals(identity.BusInfo, busInfo, StringComparison.OrdinalIgnoreCase))
                    return path;
            }
            catch
            {
                // An unrelated or inaccessible video node must not hide the VBI device.
            }
        }
        return null;
    }

    private static byte[] BuildVideoPreviewBgra(
        LinuxV4l2VideoFrame frame,
        int outputWidth,
        int outputHeight)
    {
        const uint Yu12 = 0x32315559;
        const uint Yv12 = 0x32315659;
        const uint Yuyv = 0x56595559;
        const uint Uyvy = 0x59565955;
        const uint Grey = 0x59455247;
        var output = new byte[checked(outputWidth * outputHeight * 4)];
        int yStride = frame.BytesPerLine > 0
            ? frame.BytesPerLine
            : frame.PixelFormat is Yuyv or Uyvy
                ? checked(frame.Width * 2)
                : frame.Width;
        int chromaStride = Math.Max(yStride / 2, 1);
        int yPlaneSize = checked(yStride * frame.Height);
        int chromaPlaneSize = checked(chromaStride * ((frame.Height + 1) / 2));

        for (int outputY = 0; outputY < outputHeight; outputY++)
        for (int outputX = 0; outputX < outputWidth; outputX++)
        {
            int sourceX = Math.Min(outputX * frame.Width / outputWidth, frame.Width - 1);
            int sourceY = Math.Min(outputY * frame.Height / outputHeight, frame.Height - 1);
            bool interlaced = frame.Field is 4 or 8 or 9;
            if (interlaced)
            {
                // Bob-deinterlace from the first field. The preview is meant for
                // identifying the source, and displaying both temporally distinct
                // fields directly creates combing on VHS motion.
                sourceY &= ~1;
            }
            int y, u = 128, v = 128;
            switch (frame.PixelFormat)
            {
                case Yu12:
                case Yv12:
                    y = frame.Data[sourceY * yStride + sourceX];
                    int chromaRow = interlaced
                        ? (sourceY / 4) * 2 + sourceY % 2
                        : sourceY / 2;
                    int chromaIndex = chromaRow * chromaStride + sourceX / 2;
                    int firstChromaOffset = yPlaneSize;
                    int secondChromaOffset = yPlaneSize + chromaPlaneSize;
                    u = frame.Data[(frame.PixelFormat == Yu12 ? firstChromaOffset : secondChromaOffset) + chromaIndex];
                    v = frame.Data[(frame.PixelFormat == Yu12 ? secondChromaOffset : firstChromaOffset) + chromaIndex];
                    break;
                case Yuyv:
                {
                    int pair = sourceY * yStride + (sourceX & ~1) * 2;
                    y = frame.Data[pair + (sourceX & 1) * 2];
                    u = frame.Data[pair + 1];
                    v = frame.Data[pair + 3];
                    break;
                }
                case Uyvy:
                {
                    int pair = sourceY * yStride + (sourceX & ~1) * 2;
                    u = frame.Data[pair];
                    y = frame.Data[pair + 1 + (sourceX & 1) * 2];
                    v = frame.Data[pair + 2];
                    break;
                }
                case Grey:
                    y = frame.Data[sourceY * yStride + sourceX];
                    break;
                default:
                    throw new NotSupportedException(
                        $"Video preview does not support pixel format {FourCc(frame.PixelFormat)}.");
            }

            int c = Math.Max(y - 16, 0);
            int d = u - 128;
            int e = v - 128;
            byte red = (byte)Math.Clamp((298 * c + 409 * e + 128) >> 8, 0, 255);
            byte green = (byte)Math.Clamp((298 * c - 100 * d - 208 * e + 128) >> 8, 0, 255);
            byte blue = (byte)Math.Clamp((298 * c + 516 * d + 128) >> 8, 0, 255);
            int target = (outputY * outputWidth + outputX) * 4;
            output[target] = blue;
            output[target + 1] = green;
            output[target + 2] = red;
            output[target + 3] = 255;
        }
        return output;
    }

    private static byte[] ScaleBgraFrame(
        byte[] source, int sourceWidth, int sourceHeight, int sourceStride,
        int targetWidth, int targetHeight)
    {
        var target = new byte[checked(targetWidth * targetHeight * 4)];
        for (int y = 0; y < targetHeight; y++)
        {
            int sourceY = Math.Min(sourceHeight - 1, y * sourceHeight / targetHeight);
            for (int x = 0; x < targetWidth; x++)
            {
                int sourceX = Math.Min(sourceWidth - 1, x * sourceWidth / targetWidth);
                int from = sourceY * sourceStride + sourceX * 4;
                int to = (y * targetWidth + x) * 4;
                target[to] = source[from];
                target[to + 1] = source[from + 1];
                target[to + 2] = source[from + 2];
                target[to + 3] = 255;
            }
        }
        return target;
    }

    private static string FourCc(uint value) => new string(new[]
    {
        (char)(value & 0xFF),
        (char)((value >> 8) & 0xFF),
        (char)((value >> 16) & 0xFF),
        (char)((value >> 24) & 0xFF),
    });

    private static string VideoFieldName(uint field) => field switch
    {
        1 => "progressive",
        2 => "top field",
        3 => "bottom field",
        4 => "interlaced",
        5 => "sequential top/bottom",
        6 => "sequential bottom/top",
        7 => "alternating fields",
        8 => "interlaced top-first",
        9 => "interlaced bottom-first",
        _ => $"field {field}",
    };

    private static bool TryFindRawVbiBurstEnd(
        byte[] rawFrame,
        int samplesPerLine,
        int physicalLine,
        int detectedStart,
        double nominalSpan,
        double minimumSignalRange,
        out double endSample)
    {
        endSample = -1;
        if (samplesPerLine <= 0 || physicalLine < 0
            || rawFrame.Length < (physicalLine + 1) * samplesPerLine)
            return false;

        int lineOffset = physicalLine * samplesPerLine;
        int activeFrom = Math.Clamp(detectedStart + 24, 1, samplesPerLine - 2);
        int activeTo = Math.Clamp(
            (int)Math.Round(detectedStart + nominalSpan * 0.55),
            activeFrom + 1, samplesPerLine - 1);
        byte activeMinimum = 255;
        byte activeMaximum = 0;
        for (int sample = activeFrom; sample < activeTo; sample++)
        {
            byte value = rawFrame[lineOffset + sample];
            activeMinimum = Math.Min(activeMinimum, value);
            activeMaximum = Math.Max(activeMaximum, value);
        }
        double activeRange = activeMaximum - activeMinimum;
        if (activeRange < minimumSignalRange) return false;

        // DirectShow/WDM drivers can leave stale DMA or PCI padding after the
        // useful waveform. Find the first sustained quiet interval and ignore
        // everything after it, rather than selecting the strongest later edge.
        int quietRunLength = Math.Clamp(
            (int)Math.Round(nominalSpan / 35.0), 32, 48);
        int searchFrom = Math.Max(
            2,
            // Do not confuse a long constant run inside packet data with the
            // real transition into the flat post-packet portion of the line.
            (int)Math.Round(detectedStart + nominalSpan * 0.78));
        int searchTo = Math.Min(
            samplesPerLine - 2,
            (int)Math.Round(detectedStart + nominalSpan * 1.08));
        if (searchTo <= searchFrom) return false;

        double quietTransitionThreshold = Math.Max(1.5, activeRange / 80.0);
        int quietRun = 0;
        int quietStart = -1;
        for (int sample = searchFrom; sample <= searchTo; sample++)
        {
            int transition = Math.Abs(
                rawFrame[lineOffset + sample]
                - rawFrame[lineOffset + sample - 1]);
            if (transition <= quietTransitionThreshold)
            {
                quietRun++;
                if (quietRun < quietRunLength) continue;
                quietStart = sample - quietRunLength + 1;
                break;
            }
            quietRun = 0;
        }
        if (quietStart < 0)
        {
            // The selected line window can end while the packet is still active
            // (notably a 1440-sample DirectShow profile). In that case the only
            // honest endpoint available is the final captured sample.
            int tailFrom = Math.Max(1, samplesPerLine - quietRunLength);
            double tailTransitionEnergy = 0;
            for (int sample = tailFrom; sample < samplesPerLine; sample++)
                tailTransitionEnergy += Math.Abs(
                    rawFrame[lineOffset + sample]
                    - rawFrame[lineOffset + sample - 1]);
            tailTransitionEnergy /= Math.Max(samplesPerLine - tailFrom, 1);
            if (tailTransitionEnergy > quietTransitionThreshold)
            {
                endSample = samplesPerLine - 1;
                return true;
            }
            return false;
        }

        double transitionThreshold = Math.Max(2.0, activeRange * 0.08);
        int refineWidth = Math.Clamp(quietRunLength / 2, 12, 24);
        int refineFrom = Math.Max(searchFrom, quietStart - refineWidth);
        int refineTo = quietStart;
        int lastTransition = -1;
        for (int sample = refineFrom; sample <= refineTo; sample++)
        {
            double contrast = Math.Abs(
                rawFrame[lineOffset + sample + 1]
                - rawFrame[lineOffset + sample - 1]);
            if (contrast >= transitionThreshold) lastTransition = sample;
        }
        endSample = lastTransition >= 0 ? lastTransition + 0.5 : quietStart;
        return true;
    }

    private static byte[] BuildRawVbiPreview(
        byte[] rawFrame,
        int samplesPerLine,
        int firstLine,
        int lineCount,
        int displayedSamples,
        int outputWidth,
        int outputHeight,
        int clockSearchStart,
        int clockSearchEnd,
        IReadOnlyList<int> clockSearchOffsets,
        IReadOnlyList<int> detectedClockStarts,
        IReadOnlyList<int> detectedLineEnds,
        IReadOnlyList<bool> pllAdjustedLines,
        IReadOnlyList<int> manualLineEndSamples,
        int selectedLineStart,
        int selectedLineCount,
        out byte minimumSample,
        out byte maximumSample)
    {
        var pixels = new byte[checked(outputWidth * outputHeight * 4)];
        minimumSample = 0;
        maximumSample = 0;
        if (samplesPerLine <= 0 || firstLine < 0 || lineCount <= 0
            || displayedSamples <= 0
            || rawFrame.Length < samplesPerLine * (firstLine + lineCount))
            return pixels;

        displayedSamples = Math.Min(displayedSamples, samplesPerLine);

        minimumSample = 255;
        maximumSample = 0;
        for (int line = 0; line < lineCount; line++)
        for (int sample = 0; sample < displayedSamples; sample++)
        {
            byte value = rawFrame[(firstLine + line) * samplesPerLine + sample];
            minimumSample = Math.Min(minimumSample, value);
            maximumSample = Math.Max(maximumSample, value);
        }
        int sampleRange = Math.Max(maximumSample - minimumSample, 1);

        for (int outputY = 0; outputY < outputHeight; outputY++)
        {
            int sourceLine = Math.Min(outputY * lineCount / outputHeight, lineCount - 1);
            int sourceLineOffset = (firstLine + sourceLine) * samplesPerLine;
            int outputOffset = outputY * outputWidth * 4;
            for (int outputX = 0; outputX < outputWidth; outputX++)
            {
                int pixelOffset = outputOffset + outputX * 4;
                int start = outputX * displayedSamples / outputWidth;
                int end = Math.Max((outputX + 1) * displayedSamples / outputWidth, start + 1);
                int sum = 0;
                for (int sample = start; sample < end; sample++)
                    sum += rawFrame[sourceLineOffset + sample];
                int sampleValue = sum / (end - start);
                byte displayed = (byte)((sampleValue - minimumSample) * 255 / sampleRange);
                pixels[pixelOffset] = displayed;
                pixels[pixelOffset + 1] = displayed;
                pixels[pixelOffset + 2] = displayed;
                pixels[pixelOffset + 3] = 255;
            }
        }

        // Mark the preset's raw-sample window used to locate the clock run-in.
        DrawSearchMarker(clockSearchStart, 0x00, 0xA5, 0xFF); // orange (BGRA)
        DrawSearchMarker(clockSearchEnd, 0xFF, 0xD7, 0x00);   // cyan (BGRA)
        DrawDetectedMarkers();
        DrawLineEndMarkers();
        DrawManualEndMarkers();
        DrawSelectedBankOutline();
        return pixels;

        void DrawDetectedMarkers()
        {
            int markerWidth = Math.Max(1, (int)Math.Round(outputWidth / 500.0 * 2));
            for (int y = 0; y < outputHeight; y++)
            {
                int sourceLine = Math.Min(y * lineCount / outputHeight, lineCount - 1);
                if (sourceLine >= detectedClockStarts.Count) continue;
                int sample = detectedClockStarts[sourceLine];
                if (sample < 0 || sample >= displayedSamples) continue;
                int x = (int)Math.Round(sample * (outputWidth - 1.0) / displayedSamples);
                for (int dx = 0; dx < markerWidth && x + dx < outputWidth; dx++)
                {
                    int offset = (y * outputWidth + x + dx) * 4;
                    pixels[offset] = 0x40;
                    pixels[offset + 1] = 0xFF;
                    pixels[offset + 2] = 0x40;
                    pixels[offset + 3] = 0xFF;
                }
            }
        }

        void DrawLineEndMarkers()
        {
            int markerWidth = Math.Max(1, (int)Math.Round(outputWidth / 500.0 * 2));
            for (int y = 0; y < outputHeight; y++)
            {
                int sourceLine = Math.Min(y * lineCount / outputHeight, lineCount - 1);
                if (sourceLine >= detectedLineEnds.Count) continue;
                int sample = detectedLineEnds[sourceLine];
                if (sample < 0 || sample >= displayedSamples) continue;
                bool adjusted = sourceLine < pllAdjustedLines.Count
                    && pllAdjustedLines[sourceLine];
                int x = (int)Math.Round(sample * (outputWidth - 1.0) / displayedSamples);
                for (int dx = 0; dx < markerWidth && x + dx < outputWidth; dx++)
                {
                    int offset = (y * outputWidth + x + dx) * 4;
                    pixels[offset] = adjusted ? (byte)0xFF : (byte)0x20;
                    pixels[offset + 1] = adjusted ? (byte)0x40 : (byte)0xE0;
                    pixels[offset + 2] = 0xFF;
                    pixels[offset + 3] = 0xFF;
                }
            }
        }

        void DrawManualEndMarkers()
        {
            int markerWidth = Math.Max(1, (int)Math.Round(outputWidth / 500.0 * 2));
            for (int y = 0; y < outputHeight; y++)
            {
                int sourceLine = Math.Min(y * lineCount / outputHeight, lineCount - 1);
                if (sourceLine >= manualLineEndSamples.Count) continue;
                int sample = manualLineEndSamples[sourceLine];
                if (sample < 0 || sample >= displayedSamples) continue;
                int x = (int)Math.Round(sample * (outputWidth - 1.0) / displayedSamples);
                for (int dx = 0; dx < markerWidth && x + dx < outputWidth; dx++)
                {
                    int offset = (y * outputWidth + x + dx) * 4;
                    pixels[offset] = 0x20;
                    pixels[offset + 1] = 0x20;
                    pixels[offset + 2] = 0xFF;
                    pixels[offset + 3] = 0xFF;
                }
            }
        }

        void DrawSelectedBankOutline()
        {
            if (selectedLineCount <= 0 || selectedLineStart < 0
                || selectedLineStart >= lineCount)
                return;

            int endLine = Math.Min(selectedLineStart + selectedLineCount, lineCount);
            int top = selectedLineStart * outputHeight / lineCount;
            int bottom = Math.Max(top, endLine * outputHeight / lineCount - 1);
            const int thickness = 2;
            for (int y = top; y <= bottom; y++)
            for (int x = 0; x < outputWidth; x++)
            {
                bool border = y < top + thickness || y > bottom - thickness
                    || x < thickness || x >= outputWidth - thickness;
                if (!border) continue;
                int offset = (y * outputWidth + x) * 4;
                pixels[offset] = 0xFF;     // blue
                pixels[offset + 1] = 0x66; // green
                pixels[offset + 2] = 0xCC; // red
                pixels[offset + 3] = 0xFF;
            }
        }

        void DrawSearchMarker(int baseSample, byte blue, byte green, byte red)
        {
            // The bitmap is scaled down to the 500 px preview. Keep each marker
            // two visible pixels wide after that scaling.
            int markerWidth = Math.Max(
                1, (int)Math.Round(outputWidth / 500.0 * 2));
            for (int y = 0; y < outputHeight; y++)
            {
            int sourceLine = Math.Min(y * lineCount / outputHeight, lineCount - 1);
            int lineCorrection = sourceLine < clockSearchOffsets.Count
                ? clockSearchOffsets[sourceLine]
                : 0;
            int sample = baseSample + lineCorrection;
            if (sample < 0 || sample >= displayedSamples) continue;
            int x = (int)Math.Round(sample * (outputWidth - 1.0) / displayedSamples);
            for (int dx = 0; dx < markerWidth && x + dx < outputWidth; dx++)
            {
                int offset = (y * outputWidth + x + dx) * 4;
                pixels[offset] = blue;
                pixels[offset + 1] = green;
                pixels[offset + 2] = red;
                pixels[offset + 3] = 255;
            }
            }
        }
    }

    private static void UpdateBgraBitmap(
        WriteableBitmap bitmap,
        byte[] pixels,
        int width,
        int height)
    {
        using ILockedFramebuffer framebuffer = bitmap.Lock();
        int rowBytes = width * 4;
        for (int row = 0; row < height; row++)
        {
            Marshal.Copy(
                pixels,
                row * rowBytes,
                IntPtr.Add(framebuffer.Address, row * framebuffer.RowBytes),
                rowBytes);
        }
    }

    private static List<LiveCaptureInterface> DiscoverDeviceFiles(
        IReadOnlyList<string> patterns,
        string kind)
    {
        var result = new List<LiveCaptureInterface>();
        foreach (string pattern in patterns)
        {
            try
            {
                result.AddRange(Directory.EnumerateFiles("/dev", pattern)
                    .Select(path => new LiveCaptureInterface(Path.GetFileName(path), path, kind)));
            }
            catch
            {
                // Missing permissions or a disappearing hot-plug interface should
                // not prevent the dialog from listing the remaining devices.
            }
        }
        return result
            .GroupBy(item => item.Path, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void OnNativeOpenTcpVbiCaptureClicked(object? sender, EventArgs e) =>
        OnOpenTcpVbiCaptureClicked(sender, new RoutedEventArgs());

    private async void OnOpenTcpVbiCaptureClicked(object? sender, RoutedEventArgs e)
    {
        var address = new TextBox { Text = "tcp://127.0.0.1:5556", MinWidth = 390 };
        ComboBox rawVbiStorageCombo = CreateRawVbiStorageCombo();
        var connect = new Button { Content = "Continue", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window
        {
            Title = "Open VBI TCP stream", SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(18), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "VBI-only TBC server (trusted LAN)" }, address,
                    new TextBlock { Text = "TeletextRecoveReese or Oxide RF VBI server", Foreground = Brushes.LightGray },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 12,
                        Children =
                        {
                            new TextBlock { Text = "Raw VBI", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                            rawVbiStorageCombo,
                        },
                    },
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, connect } },
                },
            },
        };
        string? endpoint = null;
        LiveRawVbiStorage rawVbiStorage = LiveRawVbiStorage.None;
        string? rawVbiDestination = null;
        connect.Click += async (_, _) =>
        {
            rawVbiStorage = SelectedRawVbiStorageOf(rawVbiStorageCombo);
            if (rawVbiStorage == LiveRawVbiStorage.SpecificLocation)
            {
                rawVbiDestination = await PickLiveRawVbiDestinationAsync(dialog);
                if (rawVbiDestination is null) return;
            }
            _sessionState.LiveRawVbiStorageMode = rawVbiStorage;
            endpoint = address.Text?.Trim();
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        if (string.IsNullOrWhiteSpace(endpoint)) return;
        _sessionState.LastCaptureCardPresetName = "VHS-decode VBI-only TBC";
        var selection = await ShowVbiPresetSelectionAsync();
        if (selection is null) return;
        // A TeletextRecoveReese VBI server sends its own format; the connection
        // rejects other presets only for a headerless VHS-decode stream.
        var preset = selection.Value.Preset;
        await StartLiveVbiCaptureAsync(new LiveCaptureInterface(endpoint, endpoint, "TCP"),
            preset, null, rawVbiStorage, _sessionState.KeepEmptyLiveCapturePackets ?? false,
            null, null, null, null, endpoint, rawVbiDestination: rawVbiDestination);
    }

    private async void OnOpenVbiCaptureClicked(object? sender, RoutedEventArgs e)
    {
        var files = await OpenFilePickerRememberingFolderAsync(new FilePickerOpenOptions
        {
            Title = "Open raw VBI capture",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Raw VBI captures") { Patterns = new[] { "*.vbi", "*.tbc" } },
                FilePickerFileTypes.All,
            },
        });
        IStorageFile? file = files.Count > 0 ? files[0] : null;
        if (file is null) return;
        await OpenVbiCaptureFileAsync(file);
    }

    private async Task OpenVbiCaptureFileAsync(IStorageFile file)
    {
        if (!file.Path.IsFile)
        {
            await ShowMessageAsync("Open VBI capture", "VBI deconvolution currently requires a local file.");
            return;
        }

        var selection = await ShowVbiPresetSelectionAsync();
        if (selection is null) return;
        CaptureCardPreset preset = selection.Value.Preset;
        int extraRoll = _sessionState.VbiExtraRoll ?? 0;
        VbiTapeFormat tapeFormat = _sessionState.VbiTapeFormat ?? VbiTapeFormat.Vhs;
        bool equalizeLineLevels = _sessionState.VbiEqualizeLineLevels ?? false;
        bool showLivePreview = _sessionState.ShowLiveDeconvolvedPage ?? true;
        _sessionState.LastCaptureCardPresetName = preset.Name;
        SaveSessionState();

        string inputPath = file.Path.LocalPath;
        if (selection.Value.AdvancedMode)
        {
            await StartLiveVbiCaptureAsync(
                new LiveCaptureInterface(Path.GetFileName(inputPath), inputPath, "File"),
                preset, null, LiveRawVbiStorage.None, _sessionState.KeepEmptyLiveCapturePackets ?? false,
                null, null, null, null, inputPath);
            return;
        }
        string temporaryOutput = Path.Combine(Path.GetTempPath(), $"TeletextRecoveReese-{Guid.NewGuid():N}.t42");
        using var cancellation = new CancellationTokenSource();
        string decoderName = _sessionState.VbiDecodingMethod == VbiDecodingMethod.Mlse ? "MLSE" : "OpenCL";
        var phaseText = new TextBlock { Text = $"Preparing {decoderName} deconvolution…", TextWrapping = TextWrapping.Wrap };
        var detailText = new TextBlock { Foreground = Brushes.LightGray };
        var timingText = new TextBlock { Text = "Elapsed 00:00:00   Expected: calculating…", Foreground = Brushes.LightGray };
        var showLiveCheckBox = new CheckBox
        {
            Content = "Show deconvolved page",
            IsChecked = showLivePreview,
        };
        var progressBar = new ProgressBar { Width = 480, Minimum = 0, Maximum = 100 };
        var abortButton = new Button { Content = "Abort", Width = 90 };
        Grid.SetColumn(abortButton, 1);
        var progressDialog = new Window
        {
            Title = "Deconvolving VBI capture",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Width = 500,
                Margin = new Thickness(18),
                Spacing = 12,
                Children =
                {
                    phaseText,
                    progressBar,
                    detailText,
                    timingText,
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            showLiveCheckBox,
                            abortButton,
                        },
                    },
                },
            },
        };
        bool allowClose = false;
        progressDialog.Closing += (_, args) =>
        {
            if (allowClose) return;
            args.Cancel = true;
            cancellation.Cancel();
            abortButton.IsEnabled = false;
            phaseText.Text = "Aborting…";
        };
        abortButton.Click += (_, _) =>
        {
            cancellation.Cancel();
            abortButton.IsEnabled = false;
            phaseText.Text = "Aborting…";
        };

        VbiDeconvolutionResult? result = null;
        Exception? failure = null;
        var elapsedTimer = Stopwatch.StartNew();
        PageAssembler? liveAssembler = null;
        int livePacketIndex = 0;
        void InitializeLivePreview()
        {
            if (liveAssembler is not null) return;
            _store.Clear();
            _broadcastPackets.Clear();
            ResetBroadcastSampleRange();
            ClearBroadcastPane();
            _broadcastFileOpen = true;
            BroadcastPaneGrid.IsVisible = true;
            BroadcastGrid.IsActive = true;
            SquashGrid.IsActive = false;
            SquashGrid.ClearSelection();
            BroadcastInfoText.Text = $"Full broadcast — {Path.GetFileName(inputPath)}";
            BroadcastFilePathText.Text = $"{Path.GetFileName(inputPath)} — live deconvolution";
            UpdateWorkspacePaneVisibility();
            UpdateG0SubsetMenuChecks();
            FitWindowToContent();
            liveAssembler = new PageAssembler(_store, decodeEnhancements: false);
        }
        var packetReporter = new ToggleablePacketProgress(showLivePreview, packets =>
        {
            if (showLiveCheckBox.IsChecked != true) return;
            if (liveAssembler is null) InitializeLivePreview();
            TeletextPage? latestPage = null;
            foreach (byte[] packet in packets)
            {
                _broadcastPackets.Add(packet);
                liveAssembler!.Feed(packet, livePacketIndex++);
                if (liveAssembler.LastFinalizedPage is { } finalized
                    && HasPreviewBody(finalized))
                    latestPage = finalized;
            }
            if (latestPage is not null)
            {
                ApplyFileG0SubsetToPage(latestPage);
                BroadcastGrid.Page = latestPage;
                UpdateFastextToolbars();
                BroadcastGrid.InvalidateVisual();
                BroadcastFilePathText.Text =
                    $"{Path.GetFileName(inputPath)} — live — {latestPage.Magazine}{latestPage.PageNumber:X2}-{latestPage.SubPage:X4} — {_broadcastPackets.Count:N0} packets";
            }
        });
        if (showLivePreview) InitializeLivePreview();
        showLiveCheckBox.IsCheckedChanged += (_, _) =>
        {
            bool enabled = showLiveCheckBox.IsChecked == true;
            if (enabled && liveAssembler is null)
            {
                // Packets are deliberately dropped while preview is disabled. Start
                // a fresh live assembler so later body rows cannot attach to a page
                // whose intervening header was skipped.
                liveAssembler = null;
                livePacketIndex = 0;
                InitializeLivePreview();
            }
            packetReporter.Enabled = enabled;
            if (!enabled)
            {
                liveAssembler = null;
                livePacketIndex = 0;
            }
            _sessionState.ShowLiveDeconvolvedPage = enabled;
            SaveSessionState();
        };
        VbiDeconvolutionProgress lastProgress = default;
        var reporter = new Progress<VbiDeconvolutionProgress>(value =>
        {
            lastProgress = value;
            progressBar.Value = value.Percent;
            phaseText.Text = $"Deconvolving with {decoderName} — {value.Percent:0.0}%";
            detailText.Text = $"Lines {value.ProcessedLines:N0}/{value.TotalLines:N0}   Teletext {value.TeletextLines:N0}   Packets {value.PacketsWritten:N0}";
            TimeSpan elapsed = elapsedTimer.Elapsed;
            if (value.ProcessedLines > 0 && value.TotalLines > 0)
            {
                double totalSeconds = elapsed.TotalSeconds * value.TotalLines / value.ProcessedLines;
                TimeSpan expectedTotal = TimeSpan.FromSeconds(Math.Max(totalSeconds, 0));
                TimeSpan remaining = expectedTotal > elapsed ? expectedTotal - elapsed : TimeSpan.Zero;
                timingText.Text = $"Elapsed {FormatVbiDuration(elapsed)}   Expected {FormatVbiDuration(expectedTotal)}   Remaining {FormatVbiDuration(remaining)}";
            }
            else
            {
                timingText.Text = $"Elapsed {FormatVbiDuration(elapsed)}   Expected: calculating…";
            }
        });
        _ = Task.Run(async () =>
        {
            try
            {
                await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var output = new FileStream(temporaryOutput, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var options = new VbiCaptureOptions(
                    preset.Name, preset.SampleRate, preset.LineLength, preset.LineStart,
                    preset.LineStartEnd, preset.SampleType == "UInt16", preset.FieldLines,
                    preset.FieldRangeStart, preset.FieldRangeEnd,
                    preset.StandardDeviationThreshold,
                    preset.SignalLevelThreshold, preset.CriFcRangeThreshold,
                    preset.CriFcConfidenceThreshold,
                    ExtraRoll: extraRoll,
                    TapeFormat: tapeFormat,
                    EqualizeLineLevels: equalizeLineLevels,
                    DecodingMethod: _sessionState.VbiDecodingMethod ?? VbiDecodingMethod.PatternMatching);
                result = await VbiDeconvolutionEngine.DeconvolveAsync(
                    input, output, options, reporter, packetReporter, cancellation.Token);
            }
            catch (Exception ex) { failure = ex; }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                allowClose = true;
                progressDialog.Close();
            });
        });
        await progressDialog.ShowDialog(this);
        packetReporter.Enabled = false;
        bool openingPartialCapture = false;

        void DiscardPartialPreview()
        {
            if (liveAssembler is null) return;
            _store.Clear();
            _broadcastPackets.Clear();
            ResetBroadcastSampleRange();
            ClearBroadcastPane();
            BroadcastInfoText.Text = "Full broadcast";
            BroadcastFilePathText.Text = FormatFileFooter(null, 0);
            if (_squashFileOpen)
            {
                SquashGrid.IsActive = true;
                BroadcastGrid.IsActive = false;
            }
            UpdateWorkspacePaneVisibility();
            UpdateWindowAndPaneTitles();
            FitWindowToContent();
        }

        try
        {
            if (failure is OperationCanceledException || cancellation.IsCancellationRequested)
            {
                packetReporter.Enabled = false;
                long partialPacketCount = File.Exists(temporaryOutput)
                    ? new FileInfo(temporaryOutput).Length / 42
                    : lastProgress.PacketsWritten;
                if (partialPacketCount <= 0)
                {
                    DiscardPartialPreview();
                    await ShowMessageAsync("VBI deconvolution", "Deconvolution was aborted before any Teletext packets were recovered.");
                    return;
                }

                bool openPartial = await ConfirmOpenPartialVbiAsync(partialPacketCount);
                if (!openPartial)
                {
                    DiscardPartialPreview();
                    return;
                }

                result = new VbiDeconvolutionResult(
                    lastProgress.ProcessedLines,
                    lastProgress.TeletextLines,
                    partialPacketCount,
                    "OpenCL — partial capture (aborted)");
                openingPartialCapture = true;
                failure = null;
            }
            if (failure is not null)
            {
                await ShowMessageAsync("VBI deconvolution failed", failure.Message);
                return;
            }
            if (result is null || result.PacketsWritten == 0)
            {
                await ShowMessageAsync("VBI deconvolution", "No Teletext packets were recovered. Check the capture-card preset and input format.");
                return;
            }

            _broadcastStreamIdentity = AnalyzeTeletextStreamIdentity(_broadcastPackets);
            IStorageFile? savedOutputFile = await SaveFilePickerRememberingFolderAsync(new FilePickerSaveOptions
            {
                Title = "Save deconvolved T42 capture (Cancel to open without saving)",
                SuggestedFileName = SuggestedTeletextFileName(
                    _broadcastStreamIdentity,
                    $"{Path.GetFileNameWithoutExtension(inputPath)}.t42"),
                DefaultExtension = "t42",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Raw Teletext packet stream") { Patterns = new[] { "*.t42" } },
                },
            });
            string? savedOutputPath = savedOutputFile?.Path.IsFile == true
                ? savedOutputFile.Path.LocalPath
                : null;
            if (savedOutputFile is not null && savedOutputPath is null)
            {
                await ShowMessageAsync("Save deconvolved capture", "The selected destination is not a local file.");
                return;
            }
            if (savedOutputPath is not null
                && string.Equals(Path.GetFullPath(savedOutputPath), Path.GetFullPath(inputPath), StringComparison.OrdinalIgnoreCase))
            {
                await ShowMessageAsync("Save deconvolved capture", "The output file cannot be the same as the source VBI capture.");
                return;
            }

            if (savedOutputPath is not null)
            {
                try
                {
                    File.Copy(temporaryOutput, savedOutputPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    await ShowMessageAsync("Could not save deconvolved capture", ex.Message);
                    return;
                }
            }

            CaptureRecentFilePositions();
            string decodedPath = savedOutputPath ?? temporaryOutput;
            await using var decoded = File.OpenRead(decodedPath);
            await LoadBroadcastStreamAsync(decoded, savedOutputPath ?? inputPath);
            if (savedOutputPath is not null)
            {
                await RememberFileAsync(savedOutputPath, broadcast: true);
            }
            else
            {
                // A raw VBI source cannot be restored later by the ordinary T42
                // session loader. Keep its visible source name only for this run.
                _broadcastFilePath = null;
                _sessionState.BroadcastFilePath = null;
                UpdateWindowAndPaneTitles();
                SaveSessionState();
            }
            await ShowMessageAsync(
                openingPartialCapture ? "Partial VBI capture opened" : "VBI deconvolution complete",
                $"Recovered {result.PacketsWritten:N0} packets from {result.TeletextLines:N0} detected Teletext lines.\nDecoder: {result.OpenClDevice}");
        }
        finally
        {
            try { if (File.Exists(temporaryOutput)) File.Delete(temporaryOutput); } catch { }
        }
    }

    private static string FormatVbiDuration(TimeSpan value)
    {
        if (value.TotalDays >= 1)
            return $"{(int)value.TotalDays}.{value:hh\\:mm\\:ss}";
        return value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
    }

    private NumericUpDown CreateVbiExtraRollControl() => new()
    {
        Minimum = -8,
        Maximum = 8,
        Increment = 1,
        FormatString = "0",
        Value = Math.Clamp(_sessionState.VbiExtraRoll ?? 0, -8, 8),
        Width = 128,
        Height = 34,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private sealed record VbiTapeFormatItem(VbiTapeFormat Format, string Name)
    {
        public override string ToString() => Name;
    }

    private ComboBox CreateVbiTapeFormatControl()
    {
        List<VbiTapeFormatItem> formats =
        [
            new(VbiTapeFormat.Vhs, "VHS (vhs-teletext)"),
            new(VbiTapeFormat.VhsComposite, "VHS (composite)"),
            new(VbiTapeFormat.VhsRf, "VHS (RF tap)"),
            new(VbiTapeFormat.Betamax, "Betamax"),
            new(VbiTapeFormat.Grundig2x4, "Grundig 2x4"),
        ];
        VbiTapeFormat selected = _sessionState.VbiTapeFormat ?? VbiTapeFormat.Vhs;
        return new ComboBox
        {
            ItemsSource = formats,
            SelectedItem = formats.FirstOrDefault(item => item.Format == selected) ?? formats[0],
            Width = 170,
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private sealed record VbiDecodingMethodItem(VbiDecodingMethod Method, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>The tape format only applies to pattern matching, so it is disabled for MLSE.</summary>
    private ComboBox CreateVbiDecodingMethodControl(ComboBox tapeFormat)
    {
        List<VbiDecodingMethodItem> methods =
        [
            new(VbiDecodingMethod.PatternMatching, "Pattern matching"),
            new(VbiDecodingMethod.Mlse, "MLSE (adaptive)"),
        ];
        VbiDecodingMethod selected = _sessionState.VbiDecodingMethod ?? VbiDecodingMethod.PatternMatching;
        var control = new ComboBox
        {
            ItemsSource = methods,
            SelectedItem = methods.FirstOrDefault(item => item.Method == selected) ?? methods[0],
            Width = 170,
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        void Update() => tapeFormat.IsEnabled =
            (control.SelectedItem as VbiDecodingMethodItem)?.Method != VbiDecodingMethod.Mlse;
        control.SelectionChanged += (_, _) => Update();
        Update();
        return control;
    }

    private void SaveVbiDecodingMethod(ComboBox control)
    {
        if (control.SelectedItem is VbiDecodingMethodItem item)
            _sessionState.VbiDecodingMethod = item.Method;
    }

    private static Grid CreateVbiDecodingMethodPanel(ComboBox control) => new()
    {
        Margin = new Thickness(0, 4),
        ColumnDefinitions = CreateVbiOptionColumns(),
        ColumnSpacing = 12,
        Children =
        {
            new TextBlock
            {
                Text = "Decoding",
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            },
            new Border
            {
                [Grid.ColumnProperty] = 1,
                Child = control,
            },
            new TextBlock
            {
                [Grid.ColumnProperty] = 2,
                Text = "MLSE learns each line's signal on the CPU, without tape patterns.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.LightGray,
                VerticalAlignment = VerticalAlignment.Center,
            },
        },
    };

    private CheckBox CreateVbiEqualizeLineLevelsCheckBox()
    {
        var checkBox = new CheckBox
        {
            Content = "Equalize line levels",
            IsChecked = _sessionState.VbiEqualizeLineLevels ?? false,
        };
        ToolTip.SetTip(
            checkBox,
            "Amplifies weak VBI lines to the level of the strongest Teletext lines before detection, "
            + "for tapes whose first VBI lines replay darker");
        return checkBox;
    }

    private void SaveVbiTapeFormat(ComboBox control)
    {
        if (control.SelectedItem is VbiTapeFormatItem item)
            _sessionState.VbiTapeFormat = item.Format;
    }

    // The option rows share their label column so the controls line up; the
    // dialog sets Grid.IsSharedSizeScope on the container holding the rows.
    private static ColumnDefinitions CreateVbiOptionColumns() =>
    [
        new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "VbiOptionLabel" },
        new ColumnDefinition(GridLength.Auto),
        new ColumnDefinition(1, GridUnitType.Star),
    ];

    private static Grid CreateVbiTapeFormatPanel(ComboBox control) => new()
    {
        Margin = new Thickness(0, 4),
        ColumnDefinitions = CreateVbiOptionColumns(),
        ColumnSpacing = 12,
        Children =
        {
            new TextBlock
            {
                Text = "Tape format",
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            },
            new Border
            {
                [Grid.ColumnProperty] = 1,
                Child = control,
            },
            new TextBlock
            {
                [Grid.ColumnProperty] = 2,
                Text = "Selects the trained signal patterns for the recording format.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.LightGray,
                VerticalAlignment = VerticalAlignment.Center,
            },
        },
    };

    private static Grid CreateVbiExtraRollPanel(NumericUpDown control) => new()
    {
        Margin = new Thickness(0, 4),
        ColumnDefinitions = CreateVbiOptionColumns(),
        ColumnSpacing = 12,
        Children =
        {
            new TextBlock
            {
                Text = "Sampling offset",
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            },
            new Border
            {
                [Grid.ColumnProperty] = 1,
                Child = control,
            },
            new TextBlock
            {
                [Grid.ColumnProperty] = 2,
                Text = "Fine-tunes signal alignment. Positive values sample later.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.LightGray,
                VerticalAlignment = VerticalAlignment.Center,
            },
        },
    };

    private async Task<(CaptureCardPreset Preset, bool AdvancedMode)?> ShowVbiPresetSelectionAsync()
    {
        _sessionState.CustomCaptureCardPresets ??= new List<CaptureCardPreset>();
        List<CaptureCardPreset> presets = BuiltInCaptureCardPresets.Concat(_sessionState.CustomCaptureCardPresets).ToList();
        var extraRoll = CreateVbiExtraRollControl();
        var tapeFormat = CreateVbiTapeFormatControl();
        var decodingMethod = CreateVbiDecodingMethodControl(tapeFormat);
        var equalizeLineLevels = CreateVbiEqualizeLineLevelsCheckBox();
        var combo = new ComboBox { Width = 420, ItemsSource = presets };
        combo.SelectedItem = presets.FirstOrDefault(p => string.Equals(p.Name, _sessionState.LastCaptureCardPresetName, StringComparison.OrdinalIgnoreCase))
                             ?? presets.FirstOrDefault();
        var details = new TextBlock { Width = 420, Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap };
        void UpdateDetails()
        {
            if (combo.SelectedItem is not CaptureCardPreset p) return;
            details.Text =
                $"{p.SampleRate:N0} Hz · {p.LineLength} samples · {p.SampleType}\n" +
                $"Line start {p.LineStart}–{p.LineStartEnd} · field {p.FieldRangeStart}–{p.FieldRangeEnd} of {p.FieldLines}\n" +
                $"Thresholds: std-dev {p.StandardDeviationThreshold:0.##} · signal {p.SignalLevelThreshold:0.##} · CRI/FC range {p.CriFcRangeThreshold:0.##} · confidence {p.CriFcConfidenceThreshold:0.##}";
        }
        combo.SelectionChanged += (_, _) => UpdateDetails();
        var advancedMode = new CheckBox
        {
            Content = "Advanced mode",
            IsChecked = _sessionState.VbiAdvancedMode ?? false,
        };
        var openButton = new Button { Content = "Deconvolve", Width = 105, IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", Width = 90, IsCancel = true };
        var dialog = new Window
        {
            Title = "Open VBI capture",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Width = 440,
                Margin = new Thickness(18),
                Spacing = 12,
                [Grid.IsSharedSizeScopeProperty] = true,
                Children =
                {
                    new TextBlock { Text = "Capture card configuration", FontSize = 16, FontWeight = FontWeight.SemiBold },
                    combo,
                    details,
                    CreateVbiDecodingMethodPanel(decodingMethod),
                    CreateVbiTapeFormatPanel(tapeFormat),
                    CreateVbiExtraRollPanel(extraRoll),
                    equalizeLineLevels,
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            advancedMode,
                            new StackPanel
                            {
                                [Grid.ColumnProperty] = 1,
                                Orientation = Orientation.Horizontal,
                                Spacing = 8,
                                Children = { cancelButton, openButton },
                            },
                        },
                    },
                },
            },
        };
        (CaptureCardPreset Preset, bool AdvancedMode)? result = null;
        openButton.Click += (_, _) =>
        {
            if (combo.SelectedItem is CaptureCardPreset selected)
            {
                result = (selected, advancedMode.IsChecked == true);
                _sessionState.VbiExtraRoll = (int)(extraRoll.Value ?? 0);
                SaveVbiTapeFormat(tapeFormat);
                SaveVbiDecodingMethod(decodingMethod);
                _sessionState.VbiEqualizeLineLevels = equalizeLineLevels.IsChecked == true;
                _sessionState.VbiAdvancedMode = advancedMode.IsChecked == true;
            }
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();
        UpdateDetails();
        await dialog.ShowDialog(this);
        return result;
    }

    private async void OnOpenSquashedClicked(object? sender, RoutedEventArgs e) =>
        await OpenSquashFileAsync();

    private async Task OpenSquashFileAsync()
    {
        var files = await OpenFilePickerRememberingFolderAsync(new FilePickerOpenOptions
        {
            Title = "Open teletext page or squashed capture",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("T42 teletext captures") { Patterns = new[] { "*.t42" } },
                FilePickerFileTypes.All
            }
        });

        var file = files.Count > 0 ? files[0] : null;
        if (file is null) return;

        string displayPath = file.Path.IsFile ? file.Path.LocalPath : file.Path.ToString();
        CaptureRecentFilePositions();
        await using var stream = await file.OpenReadAsync();
        bool openedAsBroadcast = await LoadSquashStreamAsync(stream, displayPath);
        await RememberFileAsync(
            file.Path.IsFile ? file.Path.LocalPath : null,
            broadcast: openedAsBroadcast);
    }

    private async void OnBroadcastServiceDataClicked(object? sender, RoutedEventArgs e) =>
        await ShowBroadcastServiceDataAsync();

    private async void OnNativeBroadcastServiceDataClicked(object? sender, EventArgs e) =>
        await ShowBroadcastServiceDataAsync();

    private async Task ShowBroadcastServiceDataAsync()
    {
        if (!_broadcastFileOpen) return;
        // Build the history only when requested. The modal owner cannot change
        // this capture while the dialog is open; the snapshot stabilizes its list.
        byte[][] packets = _broadcastPackets.ToArray();
        using var cancellation = new CancellationTokenSource();
        var panel = new BroadcastServiceDataPanel();
        var loading = new TextBlock { Text = "Reading broadcast service packets…", TextWrapping = TextWrapping.Wrap };
        var close = new Button
        {
            Content = "Close", IsCancel = true, IsDefault = true, MinWidth = 90,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        panel.UseDialogLayout(close);
        var dialog = new Window
        {
            Title = "Broadcast service data",
            Width = 720,
            Height = 700,
            MinWidth = 520,
            MinHeight = 320,
            CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Grid
            {
                Margin = new Thickness(18),
                RowDefinitions = new RowDefinitions("Auto,*"),
                RowSpacing = 12,
                Children =
                {
                    loading,
                    new Border { [Grid.RowProperty] = 1, Child = panel },
                },
            },
        };
        close.Click += (_, _) => dialog.Close();
        dialog.Closed += (_, _) => cancellation.Cancel();
        dialog.Opened += async (_, _) =>
        {
            try
            {
                await panel.LoadAsync(packets, cancellation.Token);
                loading.IsVisible = false;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { loading.Text = $"Could not read service data: {ex.Message}"; }
        };
        await dialog.ShowDialog(this);
    }

    private async Task LoadBroadcastStreamAsync(Stream stream, string? filePath = null)
    {
        BroadcastEditToolbar.IsVisible = true;
        BeginLoading(broadcast: true, filePath);
        try
        {
            _store.Clear();
            _broadcastPackets.Clear();
            ResetBroadcastSampleRange();
            ClearBroadcastPane();
            await IndexBroadcastStreamAsync(
                stream,
                _store,
                _broadcastPackets,
                percent => UpdateLoadingProgress(true, percent));
            _broadcastStreamIdentity = AnalyzeTeletextStreamIdentity(_broadcastPackets);
            _broadcastFilePath = filePath;
            BroadcastFilePathText.Text = FormatFileFooter(filePath, _store.TotalInstanceCount);
            // Page-menu actions must target the capture that was just opened.
            BroadcastGrid.IsActive = true;
            SquashGrid.IsActive = false;
            SquashGrid.ClearSelection();
            PopulatePageCombo();
            _broadcastFileOpen = true;
            UpdateNavigationButtons();

            if (SquashInfoText != null) SquashInfoText.IsVisible = true;
            if (SquashEditToolbar != null) SquashEditToolbar.IsVisible = true;
            UpdateWorkspacePaneVisibility();
            UpdateSquashAddressToolbarVisibility();
            UpdateG0SubsetMenuChecks();
            FitWindowToContent();
        }
        finally
        {
            EndLoading(broadcast: true);
        }
    }

    private async Task<bool> LoadSquashStreamAsync(Stream stream, string? filePath = null)
    {
        _squashPaneEstablished = true;
        bool detectedFullBroadcast = false;
        BeginLoading(broadcast: false, filePath);
        try
        {
            _squashStore.Clear();
            _squashPackets.Clear();
            _deletedSquashPacketIndices.Clear();
            ClearSquashPane();
            await AssembleStreamAsync(
                stream,
                _squashStore,
                _squashPackets,
                percent => UpdateLoadingProgress(false, percent),
                decodeEnhancements: false);
            _squashStreamIdentity = AnalyzeTeletextStreamIdentity(_squashPackets);
            detectedFullBroadcast = _squashStore.GetKnownAddresses().Any(address =>
                _squashStore.GetInstances(address.magazine, address.page, address.subpage).Count > 1);

            if (!detectedFullBroadcast)
            {
                // X/26 is deliberately skipped during format detection so a full
                // broadcast accidentally opened here stays fast. Decode it only
                // after the file has been confirmed as an editable squash/single.
                _squashStore.Clear();
                var enhancementAssembler = new PageAssembler(_squashStore, decodeEnhancements: true);
                for (int packetIndex = 0; packetIndex < _squashPackets.Count; packetIndex++)
                    enhancementAssembler.Feed(_squashPackets[packetIndex], packetIndex);
                enhancementAssembler.FinalizeAll();

                // Keep manual Page-menu selections on this newly opened file.
                SquashGrid.IsActive = true;
                BroadcastGrid.IsActive = false;
                BroadcastGrid.ClearSelection();
                if (_squashStore.TotalInstanceCount == 0)
                    InitializeBlankSquashDocument();
                else
                    PopulateSquashPageCombo();

                if (SquashInfoText != null) SquashInfoText.IsVisible = true;
                if (SquashEditToolbar != null) SquashEditToolbar.IsVisible = true;
                _squashFilePath = filePath;
                UpdateSquashFileFooter();
                _squashFileOpen = true;
                SetSquashDirty(false);
                UpdateWorkspacePaneVisibility();
                UpdateNavigationButtons();
                UpdateG0SubsetMenuChecks();
            }
        }
        finally
        {
            EndLoading(broadcast: false);
        }

        if (!detectedFullBroadcast) return false;

        await LoadCapturedPacketsAsBroadcastAsync(_squashPackets, filePath);
        _squashStreamIdentity = TeletextStreamIdentity.Empty;
        _sessionState.SquashFilePath = null;
        await ShowMessageAsync(
            "Full broadcast detected",
            "This file contains multiple versions of the same page and appears to be a full broadcast capture. It has been opened in the read-only full broadcast view.");
        return true;
    }

    private async Task LoadCapturedPacketsAsBroadcastAsync(
        IReadOnlyList<byte[]> packets,
        string? filePath)
    {
        BroadcastEditToolbar.IsVisible = true;
        BeginLoading(broadcast: true, filePath);
        try
        {
            _store.Clear();
            _broadcastPackets.Clear();
            ResetBroadcastSampleRange();
            ClearBroadcastPane();
            _squashPaneEstablished = false;

            var indexer = new BroadcastPacketIndexer(_store);
            int total = Math.Max(packets.Count, 1);
            for (int index = 0; index < packets.Count; index++)
            {
                byte[] packet = (byte[])packets[index].Clone();
                _broadcastPackets.Add(packet);
                indexer.Feed(packet, index);

                if ((index & 0x3FF) == 0)
                {
                    UpdateLoadingProgress(true, index * 100 / total);
                    await Task.Yield();
                }
            }
            indexer.FinalizeAll();
            UpdateLoadingProgress(true, 100);
            _broadcastStreamIdentity = AnalyzeTeletextStreamIdentity(_broadcastPackets);

            _broadcastFilePath = filePath;
            BroadcastFilePathText.Text = FormatFileFooter(filePath, _store.TotalInstanceCount);
            // Page-menu actions must target the capture that was just opened.
            BroadcastGrid.IsActive = true;
            SquashGrid.IsActive = false;
            SquashGrid.ClearSelection();
            PopulatePageCombo();
            _broadcastFileOpen = true;
            _squashFileOpen = false;
            _squashFilePath = null;
            SetSquashDirty(false);
            UpdateWorkspacePaneVisibility();
            UpdateNavigationButtons();
            UpdateG0SubsetMenuChecks();
            FitWindowToContent();
        }
        finally
        {
            EndLoading(broadcast: true);
        }
    }

    private void ClearBroadcastPane()
    {
        StopFlashRoll();
        _decodedBroadcastInstance = null;
        _broadcastReadOnlyExplanationShown = false;
        // Manual G0 choices apply to both views. Opening another capture must
        // not silently switch its primary or secondary subset back to Auto.
        _broadcastEnhancementsScanned.Clear();
        _broadcastFastextScanned.Clear();
        _suppressComboEvents = true;
        MagazineComboBox.Items.Clear();
        PageNumberComboBox.Items.Clear();
        SubpageComboBox.Items.Clear();
        VersionComboBox.Items.Clear();
        BroadcastGrid.Page = null;
        UpdateFastextToolbars();
        BroadcastGrid.ClearSelection();
        _broadcastFilePath = null;
        _broadcastFileOpen = false;
        _broadcastHasAppliedRepairs = false;
        _broadcastStreamIdentity = TeletextStreamIdentity.Empty;
        _suppressComboEvents = false;
        UpdateBroadcastVersionButtons();
        UpdateNavigationButtons();
    }

    private void ClearSquashPane()
    {
        // Keep the editor's manual primary/secondary G0 choices across files.
        _suppressComboEvents = true;
        SquashMagazineComboBox.Items.Clear();
        SquashPageNumberComboBox.Items.Clear();
        SquashSubpageComboBox.Items.Clear();
        _squashPage = new TeletextPage();
        SquashGrid.Page = null;
        UpdateFastextToolbars();
        SquashGrid.ClearSelection();
        EnhancementItemsControl.Items.Clear();
        EnhancementInfoText.Text = "X/26 enhancements (0)";
        EnhancementClipboardButton.IsEnabled = false;
        EnhancementCleanupButton.IsEnabled = false;
        _pageHistories.Clear();
        _deletedSquashPacketIndices.Clear();
        _structuralDirty = false;
        _squashFileOpen = false;
        _squashStreamIdentity = TeletextStreamIdentity.Empty;
        _suppressComboEvents = false;
        UpdateNavigationButtons();
        UpdateUndoToolbar();
    }

    private static async Task AssembleStreamAsync(
        Stream stream,
        PageStore store,
        List<byte[]> capturedPackets,
        Action<int> reportProgress,
        bool decodeEnhancements)
    {
        var assembler = new PageAssembler(store, decodeEnhancements);
        var packet = new byte[42];
        int filled = 0;
        long startPosition = stream.CanSeek ? stream.Position : 0;
        long totalBytes = stream.CanSeek ? Math.Max(stream.Length - startPosition, 1) : 0;
        long processedBytes = 0;
        int lastPercent = -1;

        reportProgress(0);
        await Task.Delay(1);

        while (true)
        {
            int bytesRead = await stream.ReadAsync(packet.AsMemory(filled, packet.Length - filled));
            if (bytesRead == 0) break;

            filled += bytesRead;
            processedBytes += bytesRead;

            if (totalBytes > 0)
            {
                int percent = (int)Math.Min(100, processedBytes * 100 / totalBytes);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    reportProgress(percent);
                    await Task.Delay(1);
                }
            }

            if (filled != packet.Length) continue;

            bool isPadding = TeletextPacket.IsPadding(packet);
            var capturedPacket = isPadding ? EmptyT42Packet : (byte[])packet.Clone();
            int packetIndex = capturedPackets.Count;
            capturedPackets.Add(capturedPacket);
            if (!isPadding)
                assembler.Feed(capturedPacket, packetIndex);
            filled = 0;
        }

        assembler.FinalizeAll();
        reportProgress(100);
    }

    private static async Task IndexBroadcastStreamAsync(
        Stream stream,
        PageStore store,
        List<byte[]> capturedPackets,
        Action<int> reportProgress)
    {
        var indexer = new BroadcastPacketIndexer(store);
        var packet = new byte[42];
        int filled = 0;
        long startPosition = stream.CanSeek ? stream.Position : 0;
        long totalBytes = stream.CanSeek ? Math.Max(stream.Length - startPosition, 1) : 0;
        long processedBytes = 0;
        int lastPercent = -1;

        reportProgress(0);
        while (true)
        {
            int bytesRead = await stream.ReadAsync(packet.AsMemory(filled, packet.Length - filled));
            if (bytesRead == 0) break;
            filled += bytesRead;
            processedBytes += bytesRead;

            if (totalBytes > 0)
            {
                int percent = (int)Math.Min(100, processedBytes * 100 / totalBytes);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    reportProgress(percent);
                    await Task.Yield();
                }
            }

            if (filled != packet.Length) continue;
            bool isPadding = TeletextPacket.IsPadding(packet);
            byte[] capturedPacket = isPadding ? EmptyT42Packet : (byte[])packet.Clone();
            int packetIndex = capturedPackets.Count;
            capturedPackets.Add(capturedPacket);
            if (!isPadding)
                indexer.Feed(capturedPacket, packetIndex);
            filled = 0;
        }

        indexer.FinalizeAll();
        reportProgress(100);
    }

    private void BeginLoading(bool broadcast, string? filePath)
    {
        string fileName = string.IsNullOrWhiteSpace(filePath)
            ? string.Empty
            : Path.GetFileName(filePath);

        if (broadcast)
        {
            BroadcastPaneGrid.IsVisible = true;
            BroadcastInfoText.Text = string.IsNullOrEmpty(fileName)
                ? "Full broadcast"
                : $"Full broadcast — {fileName}";
            BroadcastFilePathText.Text = FormatFileFooter(filePath, 0);
            BroadcastLoadingText.Text = "Loading... 0%";
            BroadcastLoadingOverlay.IsVisible = true;
        }
        else
        {
            SquashInfoText.IsVisible = true;
            SquashInfoText.Text = string.IsNullOrEmpty(fileName)
                ? "Squashed page"
                : $"Squashed page — {fileName}";
            SquashFilePathText.Text = FormatFileFooter(filePath, 0);
            SquashLoadingText.Text = "Loading... 0%";
            SquashLoadingOverlay.IsVisible = true;
        }

        UpdateWorkspacePaneVisibility();
        UpdateSquashAddressToolbarVisibility();
        FitWindowToContent();
    }

    private void UpdateLoadingProgress(bool broadcast, int percent)
    {
        if (broadcast)
            BroadcastLoadingText.Text = $"Loading... {percent}%";
        else
            SquashLoadingText.Text = $"Loading... {percent}%";
    }

    private void EndLoading(bool broadcast)
    {
        if (broadcast)
            BroadcastLoadingOverlay.IsVisible = false;
        else
            SquashLoadingOverlay.IsVisible = false;
    }

    private static string FormatFileFooter(string? filePath, int pagesRead) =>
        string.IsNullOrWhiteSpace(filePath)
            ? $"Pages: {pagesRead}"
            : $"{filePath} — Pages: {pagesRead}";

    private TeletextStreamIdentity AnalyzeTeletextStreamIdentity(
        IReadOnlyList<byte[]> packets)
    {
        var serviceCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dateCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var fullDateCounts = new Dictionary<DateOnly, int>();
        string? broadcastStart = null;
        string? broadcastEnd = null;
        Span<char> header = stackalloc char[32];

        foreach (byte[] packet in packets)
        {
            if (BroadcastServiceData.TryDecodeFormat1Date(packet, out DateOnly fullDate))
                fullDateCounts[fullDate] = fullDateCounts.GetValueOrDefault(fullDate) + 1;

            if (!TryDecodePacketAddress(packet, out _, out int row) || row != 0)
                continue;

            // Row 0 offsets 10-41 are the standard 32-character service header:
            // page label, 12-character service name, DD.MM. date and clock.
            for (int index = 0; index < header.Length; index++)
            {
                char value = (char)(packet[10 + index] & 0x7F);
                header[index] = value <= 0x1F
                    ? ' '
                    : value <= '~' ? value : '\0';
            }

            if (!TryReadHeaderDate(header, out string date)) continue;
            dateCounts[date] = dateCounts.GetValueOrDefault(date) + 1;
            if (TryReadHeaderTime(header, out string time))
            {
                broadcastStart ??= time;
                broadcastEnd = time;
            }

            string serviceName = string.Join(' ', new string(header.Slice(4, 12))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (!IsPlausibleServiceName(serviceName)) continue;
            serviceCounts[serviceName] = serviceCounts.GetValueOrDefault(serviceName) + 1;
        }

        static string? MostCommon(Dictionary<string, int> counts) => counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key)
            .FirstOrDefault();

        string? headerDate = MostCommon(dateCounts);
        DateOnly? selectedFullDate = SelectFullDate(fullDateCounts, headerDate);
        string? displayedFullDate = selectedFullDate is { } decodedDate
            ? BuildDisplayedFullDate(decodedDate, headerDate)
            : null;

        return new TeletextStreamIdentity(
            MostCommon(serviceCounts),
            headerDate,
            displayedFullDate,
            broadcastStart,
            broadcastEnd,
            ComputeCaptureCrc32(packets));
    }

    private static DateOnly? SelectFullDate(
        IReadOnlyDictionary<DateOnly, int> counts,
        string? headerDate)
    {
        IEnumerable<KeyValuePair<DateOnly, int>> candidates = counts;
        if (TryParseHeaderDayMonth(headerDate, out int day, out int month))
        {
            var exact = counts.Where(pair => pair.Key.Day == day && pair.Key.Month == month).ToList();
            if (exact.Count > 0)
            {
                candidates = exact;
            }
            else
            {
                var adjacent = counts.Where(pair =>
                {
                    DateOnly previous = pair.Key.AddDays(-1);
                    DateOnly next = pair.Key.AddDays(1);
                    return (previous.Day == day && previous.Month == month)
                        || (next.Day == day && next.Month == month);
                }).ToList();
                if (adjacent.Count == 0) return null;
                candidates = adjacent;
            }
        }

        return candidates
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .Select(pair => (DateOnly?)pair.Key)
            .FirstOrDefault();
    }

    private string BuildDisplayedFullDate(DateOnly decodedDate, string? headerDate)
    {
        if (!TryParseHeaderDayMonth(headerDate, out int day, out int month))
            return FormatConfiguredDate(decodedDate);

        DateOnly closest = decodedDate;
        int closestDistance = int.MaxValue;
        for (int year = decodedDate.Year - 1; year <= decodedDate.Year + 1; year++)
        {
            if (!DateOnly.TryParseExact(
                    $"{day:D2}.{month:D2}.{year:D4}",
                    "dd.MM.yyyy",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateOnly candidate))
                continue;
            int distance = Math.Abs(candidate.DayNumber - decodedDate.DayNumber);
            if (distance < closestDistance)
            {
                closest = candidate;
                closestDistance = distance;
            }
        }
        return FormatConfiguredDate(closest);
    }

    private static bool TryParseHeaderDayMonth(string? date, out int day, out int month)
    {
        day = month = 0;
        return date is { Length: 5 }
            && int.TryParse(date.AsSpan(0, 2), out day)
            && int.TryParse(date.AsSpan(3, 2), out month);
    }

    private static bool TryReadHeaderDate(ReadOnlySpan<char> header, out string date)
    {
        date = string.Empty;
        if (header.Length < 22
            || header[17] is < '0' or > '9'
            || header[18] is < '0' or > '9'
            || header[19] != '.'
            || header[20] is < '0' or > '9'
            || header[21] is < '0' or > '9')
            return false;

        int day = (header[17] - '0') * 10 + header[18] - '0';
        int month = (header[20] - '0') * 10 + header[21] - '0';
        if (day is < 1 or > 31 || month is < 1 or > 12) return false;

        date = new string(header.Slice(17, 5));
        return true;
    }

    private static bool TryReadHeaderTime(ReadOnlySpan<char> header, out string time)
    {
        time = string.Empty;
        if (header.Length < 32
            || header[24] is < '0' or > '9'
            || header[25] is < '0' or > '9'
            || header[26] != ':'
            || header[27] is < '0' or > '9'
            || header[28] is < '0' or > '9'
            || header[29] != ':'
            || header[30] is < '0' or > '9'
            || header[31] is < '0' or > '9')
            return false;

        int hour = (header[24] - '0') * 10 + header[25] - '0';
        int minute = (header[27] - '0') * 10 + header[28] - '0';
        int second = (header[30] - '0') * 10 + header[31] - '0';
        if (hour > 23 || minute > 59 || second > 59) return false;

        time = $"{hour:D2}{minute:D2}{second:D2}";
        return true;
    }

    private static string ComputeCaptureCrc32(IReadOnlyList<byte[]> packets)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte[] packet in packets)
        {
            foreach (byte value in packet)
                crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }
        return (~crc).ToString("X8", CultureInfo.InvariantCulture);
    }

    private static bool IsPlausibleServiceName(string serviceName)
    {
        if (serviceName.Length < 2 || serviceName.Count(character =>
                character is >= 'A' and <= 'Z' or >= 'a' and <= 'z') < 2)
            return false;

        return serviceName.All(character =>
            character is >= 'A' and <= 'Z'
                or >= 'a' and <= 'z'
                or >= '0' and <= '9'
                or ' ' or '-' or '&' or '+' or '.' or '/');
    }

    private string SuggestedTeletextFileName(
        TeletextStreamIdentity identity,
        string fallback,
        string? prefix = null,
        string extension = "t42")
    {
        if (string.IsNullOrWhiteSpace(identity.ServiceName)
            || string.IsNullOrWhiteSpace(identity.FullDate ?? identity.Date))
            return fallback;

        const string invalidFileNameCharacters = "<>:\"/\\|?*";
        string safeServiceName = new(identity.ServiceName
            .Select(character => invalidFileNameCharacters.Contains(character) ? '-' : character)
            .ToArray());
        safeServiceName = safeServiceName.Trim(' ', '.', '-');
        if (safeServiceName.Length == 0) return fallback;

        string safePrefix = string.IsNullOrWhiteSpace(prefix)
            ? string.Empty
            : $"{prefix.Trim()}-";
        string date = identity.FullDate ?? identity.Date!;
        if (IsFullCaptureNamingFormat())
        {
            string start = identity.BroadcastStart is { Length: >= 4 } startTime
                ? startTime[..4]
                : "unknown";
            string end = identity.BroadcastEnd is { Length: >= 4 } endTime
                ? endTime[..4]
                : "unknown";
            string crc = identity.CaptureCrc ?? "unknown";
            return $"{safePrefix}{safeServiceName}-{date}-{start}-{end}" +
                   $"-{crc}.{extension.TrimStart('.')}";
        }
        return $"{safePrefix}{safeServiceName}-{date}.{extension.TrimStart('.')}";
    }

    private void UpdateSquashFileFooter() =>
        SquashFilePathText.Text = FormatFileFooter(
            _squashFilePath,
            _squashStore.TotalInstanceCount);

    private void SetSquashDirty(bool dirty)
    {
        _squashDirty = dirty;
        UpdateWindowAndPaneTitles();
    }

    private void UpdateWindowAndPaneTitles()
    {
        UpdateSaveCapturedStreamMenuVisibility();
        UpdateClosePaneMenuAvailability();
        bool broadcastVisible = BroadcastPaneGrid.IsVisible;
        bool dualPane = broadcastVisible && _squashPaneEstablished;
        bool broadcastOnly = broadcastVisible && !_squashPaneEstablished;
        SquashHeaderStack.IsVisible = dualPane;
        BroadcastHeaderStack.IsVisible = dualPane;
        string dirtyMarker = _squashDirty ? " *" : string.Empty;
        string squashFileName = string.IsNullOrWhiteSpace(_squashFilePath)
            ? "Untitled"
            : Path.GetFileName(_squashFilePath);
        string squashPaneFileName = string.IsNullOrWhiteSpace(_squashFilePath)
            ? "Untitled"
            : Path.GetFileName(_squashFilePath);
        string broadcastFileName = string.IsNullOrWhiteSpace(_broadcastFilePath)
            ? "Untitled"
            : Path.GetFileName(_broadcastFilePath);
        string broadcastPaneFileName = broadcastFileName;
        squashFileName = AppendFullDate(squashFileName, _squashStreamIdentity);
        broadcastFileName = AppendFullDate(broadcastFileName, _broadcastStreamIdentity);
        SquashDirtyMarkerText.Text = dualPane ? dirtyMarker : string.Empty;

        if (dualPane)
        {
            Title = AppVersion.DisplayName;
            SquashInfoText.IsVisible = true;
            BroadcastInfoText.IsVisible = true;
            SquashInfoText.Text = $"Squashed page — {squashPaneFileName}";
            SquashInfoDateText.Text = FormatPaneTitleSuffix(_squashStreamIdentity);
            BroadcastInfoText.Text = $"Full broadcast — {broadcastPaneFileName}";
            BroadcastInfoDateText.Text = FormatPaneTitleSuffix(_broadcastStreamIdentity);
        }
        else if (broadcastOnly)
        {
            Title = $"{AppVersion.DisplayName} - {broadcastFileName}";
            BroadcastInfoText.IsVisible = false;
            BroadcastInfoText.Text = "Full broadcast";
            BroadcastInfoDateText.Text = string.Empty;
        }
        else
        {
            Title = $"{AppVersion.DisplayName} - {squashFileName}{dirtyMarker}";
            SquashInfoText.IsVisible = false;
            SquashInfoText.Text = "Squashed page";
            SquashInfoDateText.Text = string.Empty;
        }

        UpdateHeaderNavigationVisibility();
    }

    private static string AppendFullDate(string fileName, TeletextStreamIdentity identity) =>
        string.IsNullOrWhiteSpace(identity.FullDate)
            ? fileName
            : $"{fileName} ({identity.FullDate})";

    private static string FormatPaneTitleSuffix(
        TeletextStreamIdentity identity,
        string trailingText = "") =>
        string.IsNullOrWhiteSpace(identity.FullDate)
            ? trailingText
            : $" ({identity.FullDate}){trailingText}";

    private void UpdateHeaderNavigationVisibility()
    {
        bool dualPaneTitlesVisible = SquashPaneGrid.IsVisible
            && BroadcastPaneGrid.IsVisible
            && SquashInfoText.IsVisible
            && BroadcastInfoText.IsVisible;
        bool show = ToolbarOnBottomMenuItem.IsChecked && dualPaneTitlesVisible;
        SquashHeaderNavigation.IsVisible = show;
        BroadcastHeaderNavigation.IsVisible = show;
    }

    private bool HasUnsavedCapturedStream() =>
        _broadcastFileOpen
        && (string.IsNullOrWhiteSpace(_broadcastFilePath) || _broadcastHasAppliedRepairs)
        && _broadcastPackets.Count > 0;

    private void UpdateSaveCapturedStreamMenuVisibility()
    {
        bool visible = HasUnsavedCapturedStream();
        string header = _broadcastHasAppliedRepairs
            ? "Save repaired captured stream…"
            : "Save captured stream…";
        SaveCapturedStreamMenuItem.Header = header;
        SaveCapturedStreamMenuItem.IsVisible = visible;
        if (_nativeSaveCapturedStreamMenuItem is not null)
        {
            _nativeSaveCapturedStreamMenuItem.Header = header;
            _nativeSaveCapturedStreamMenuItem.IsVisible = visible;
        }
    }

    private void UpdateClosePaneMenuAvailability()
    {
        bool canCloseSquash = SquashPaneGrid.IsVisible && _squashFileOpen;
        bool canCloseBroadcast = BroadcastPaneGrid.IsVisible && _broadcastFileOpen;
        CloseSquashedPageMenuItem.IsEnabled = canCloseSquash;
        CloseFullBroadcastMenuItem.IsEnabled = canCloseBroadcast;
        if (_nativeCloseSquashedPageMenuItem is not null)
            _nativeCloseSquashedPageMenuItem.IsEnabled = canCloseSquash;
        if (_nativeCloseFullBroadcastMenuItem is not null)
            _nativeCloseFullBroadcastMenuItem.IsEnabled = canCloseBroadcast;
    }

    private PageHistory EnsurePageHistory(TeletextPage page)
    {
        if (_pageHistories.TryGetValue(page, out var existing)) return existing;

        var history = new PageHistory();
        history.States.Add(CapturePage(page));
        history.Position = 0;
        history.SavedPosition = 0;
        _pageHistories[page] = history;
        return history;
    }

    private static PageSnapshot CapturePage(TeletextPage page)
    {
        var snapshot = new PageSnapshot();
        for (int row = 0; row < 26; row++)
            snapshot.Rows[row] = page.RawRows[row] is { } raw ? (byte[])raw.Clone() : null;
        for (int column = 0; column < 8; column++)
            snapshot.HeaderPrefix[column] = page.Grid[column, 0];
        snapshot.FastextPacket = page.FastextPacket is { } fastext
            ? (byte[])fastext.Clone()
            : null;
        snapshot.FastextPacketIndex = page.FastextPacketIndex;
        foreach (var packet in page.EnhancementPackets.OrderBy(packet => packet.DesignationCode))
            snapshot.EnhancementPackets.Add(((byte[])packet.RawPacket.Clone(), packet.PacketIndex));
        return snapshot;
    }

    private static bool SnapshotsEqual(PageSnapshot left, PageSnapshot right)
    {
        for (int row = 0; row < 26; row++)
        {
            var a = left.Rows[row];
            var b = right.Rows[row];
            if (a is null || b is null)
            {
                if (a is not null || b is not null) return false;
            }
            else if (!a.AsSpan().SequenceEqual(b))
            {
                return false;
            }
        }
        for (int column = 0; column < 8; column++)
        {
            if (!left.HeaderPrefix[column].Equals(right.HeaderPrefix[column]))
                return false;
        }
        if (left.FastextPacketIndex != right.FastextPacketIndex) return false;
        if (left.FastextPacket is null || right.FastextPacket is null)
        {
            if (left.FastextPacket is not null || right.FastextPacket is not null) return false;
        }
        else if (!left.FastextPacket.AsSpan().SequenceEqual(right.FastextPacket))
        {
            return false;
        }
        if (left.EnhancementPackets.Count != right.EnhancementPackets.Count) return false;
        for (int index = 0; index < left.EnhancementPackets.Count; index++)
        {
            var a = left.EnhancementPackets[index];
            var b = right.EnhancementPackets[index];
            if (a.PacketIndex != b.PacketIndex || !a.RawPacket.AsSpan().SequenceEqual(b.RawPacket))
                return false;
        }
        return true;
    }

    private void CommitPageEdit(TeletextPage page)
    {
        if (!_squashPaneEstablished)
        {
            _squashPaneEstablished = true;
            UpdateWorkspacePaneVisibility();
        }

        var history = EnsurePageHistory(page);
        var snapshot = CapturePage(page);
        if (SnapshotsEqual(history.States[history.Position], snapshot))
        {
            UpdateUndoToolbar();
            UpdatePageCrcDisplays();
            return;
        }

        if (history.Position < history.States.Count - 1)
        {
            history.States.RemoveRange(
                history.Position + 1,
                history.States.Count - history.Position - 1);
            if (history.SavedPosition > history.Position)
                history.SavedPosition = -1;
        }

        history.States.Add(snapshot);
        history.Position++;
        UpdateDirtyFromHistories();
        UpdateUndoToolbar();
        UpdatePageCrcDisplays();
    }

    private void RestorePage(TeletextPage page, PageSnapshot snapshot)
    {
        SyncEnhancementPacketDeletions(page, snapshot);

        // Decode the Level-1 rows without the current enhancement overlay first.
        // Otherwise a moved diacritic can be re-applied while the old raw rows are
        // being restored and leave stale display state at its former destination.
        page.EnhancementPackets.Clear();
        PageAssembler.ApplyLevel15Enhancements(page);
        for (int row = 0; row < 26; row++)
        {
            if (snapshot.Rows[row] is { } raw)
            {
                PageAssembler.ApplyRow(page, row, (byte[])raw.Clone());
            }
            else
            {
                page.RawRows[row] = null;
                if (row < 25)
                {
                    for (int column = 0; column < 40; column++)
                        page.Grid[column, row] = Cell.Default;
                }
            }
        }
        PageAssembler.ReplaceEnhancementPackets(page, snapshot.EnhancementPackets);
        if (snapshot.FastextPacket is { } fastext)
        {
            PageAssembler.ApplyFastextPacket(
                page,
                (byte[])fastext.Clone(),
                snapshot.FastextPacketIndex);
        }
        else
        {
            page.FastextPacket = null;
            page.FastextPacketIndex = -1;
            page.FastextLinks.Clear();
        }
        for (int column = 0; column < 8; column++)
            page.Grid[column, 0] = snapshot.HeaderPrefix[column];
        UpdateFastextToolbars();
    }

    private void SyncEnhancementPacketDeletions(TeletextPage page, PageSnapshot snapshot)
    {
        if (!_pageHistories.TryGetValue(page, out var history)) return;

        var knownPacketIndices = history.States
            .SelectMany(state => state.EnhancementPackets)
            .Select(packet => packet.PacketIndex)
            .Where(index => index >= 0)
            .ToHashSet();
        var restoredPacketIndices = snapshot.EnhancementPackets
            .Select(packet => packet.PacketIndex)
            .Where(index => index >= 0)
            .ToHashSet();

        foreach (int packetIndex in knownPacketIndices)
        {
            if (restoredPacketIndices.Contains(packetIndex))
                _deletedSquashPacketIndices.Remove(packetIndex);
            else
                _deletedSquashPacketIndices.Add(packetIndex);
        }
    }

    private void UndoCurrentPage()
    {
        if (SquashGrid.Page is not { } page) return;
        var history = EnsurePageHistory(page);
        if (history.Position <= 0) return;

        history.Position--;
        RestorePage(page, history.States[history.Position]);
        UpdateEnhancementList(page);
        SquashGrid.InvalidateVisual();
        UpdateDirtyFromHistories();
        UpdateUndoToolbar();
    }

    private void RedoCurrentPage()
    {
        if (SquashGrid.Page is not { } page) return;
        var history = EnsurePageHistory(page);
        if (history.Position >= history.States.Count - 1) return;

        history.Position++;
        RestorePage(page, history.States[history.Position]);
        UpdateEnhancementList(page);
        SquashGrid.InvalidateVisual();
        UpdateDirtyFromHistories();
        UpdateUndoToolbar();
    }

    private void UpdateDirtyFromHistories()
    {
        bool dirty = _structuralDirty
            || _pageHistories.Values.Any(history => history.Position != history.SavedPosition);
        SetSquashDirty(dirty);
    }

    private void MarkHistoriesSaved()
    {
        _structuralDirty = false;
        foreach (var history in _pageHistories.Values)
            history.SavedPosition = history.Position;
        UpdateDirtyFromHistories();
    }

    private void UpdateUndoToolbar()
    {
        if (SquashGrid.Page is not { } page || !_pageHistories.TryGetValue(page, out var history))
        {
            UndoMenuItem.IsEnabled = false;
            RedoMenuItem.IsEnabled = false;
            if (_nativeUndoMenuItem is not null) _nativeUndoMenuItem.IsEnabled = false;
            if (_nativeRedoMenuItem is not null) _nativeRedoMenuItem.IsEnabled = false;
            UndoInfoText.Text = "History: 0/0";
            return;
        }

        int totalActions = history.States.Count - 1;
        UndoMenuItem.IsEnabled = history.Position > 0;
        RedoMenuItem.IsEnabled = history.Position < totalActions;
        if (_nativeUndoMenuItem is not null) _nativeUndoMenuItem.IsEnabled = history.Position > 0;
        if (_nativeRedoMenuItem is not null) _nativeRedoMenuItem.IsEnabled = history.Position < totalActions;
        UndoInfoText.Text = $"History: {history.Position}/{totalActions}";
    }

    private void OnUndoClicked(object? sender, RoutedEventArgs e) => UndoCurrentPage();
    private void OnRedoClicked(object? sender, RoutedEventArgs e) => RedoCurrentPage();

    private void OnColorModeClicked(object? sender, RoutedEventArgs e)
    {
        _mosaicColorMode = !_mosaicColorMode;
        ColorModeButton.Content = _mosaicColorMode ? "Mosaic" : "Alpha";
    }

    private void OnControlCodesClicked(object? sender, RoutedEventArgs e)
    {
        bool show = !SquashGrid.ShowControlCodes;
        SquashGrid.ShowControlCodes = show;
        ControlCodesButton.Content = show ? "Codes: on" : "Codes: off";
        ControlCodesButton.Background = show
            ? new global::Avalonia.Media.SolidColorBrush(global::Avalonia.Media.Color.Parse("#296A43"))
            : null;
    }

    private void OnBroadcastControlCodesClicked(object? sender, RoutedEventArgs e)
    {
        bool show = !BroadcastGrid.ShowControlCodes;
        BroadcastGrid.ShowControlCodes = show;
        BroadcastControlCodesButton.Content = show ? "Codes: on" : "Codes: off";
        BroadcastControlCodesButton.Background = show
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;
    }

    private void OnSelectionBytesClicked(object? sender, RoutedEventArgs e)
    {
        bool show = !SquashGrid.ShowSelectionBytes;
        SquashGrid.ShowSelectionBytes = show;
        SelectionBytesButton.Content = show ? "Bytes: on" : "Bytes: off";
        SelectionBytesButton.Background = show
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;
        _sessionState.ShowSquashSelectionBytes = show;
        SaveSessionState();
    }

    private void OnBroadcastSelectionBytesClicked(object? sender, RoutedEventArgs e)
    {
        bool show = !BroadcastGrid.ShowSelectionBytes;
        BroadcastGrid.ShowSelectionBytes = show;
        BroadcastSelectionBytesButton.Content = show ? "Bytes: on" : "Bytes: off";
        BroadcastSelectionBytesButton.Background = show
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;
        _sessionState.ShowBroadcastSelectionBytes = show;
        SaveSessionState();
    }

    private void OnDiacriticsClicked(object? sender, RoutedEventArgs e)
    {
        bool show = !SquashGrid.ShowDiacriticMarkers;
        SquashGrid.ShowDiacriticMarkers = show;
        DiacriticsButton.Content = show ? "Diacritics: on" : "Diacritics: off";
        DiacriticsButton.Background = show
            ? new global::Avalonia.Media.SolidColorBrush(global::Avalonia.Media.Color.Parse("#7A2830"))
            : null;
    }

    private void OnBroadcastDiacriticsClicked(object? sender, RoutedEventArgs e)
    {
        bool show = !BroadcastGrid.ShowDiacriticMarkers;
        BroadcastGrid.ShowDiacriticMarkers = show;
        BroadcastDiacriticsButton.Content = show ? "Diacritics: on" : "Diacritics: off";
        BroadcastDiacriticsButton.Background = show
            ? new global::Avalonia.Media.SolidColorBrush(global::Avalonia.Media.Color.Parse("#7A2830"))
            : null;

        if (show && BroadcastGrid.Page is { } page)
        {
            EnsureBroadcastEnhancementsLoaded(page);
            BroadcastGrid.InvalidateVisual();
        }
    }

    private void ApplyToggleSessionState()
    {
        bool legacyShowCodes = _sessionState.ShowControlCodes ?? false;
        bool showSquashCodes = _sessionState.ShowSquashControlCodes ?? legacyShowCodes;
        SquashGrid.ShowControlCodes = showSquashCodes;
        ControlCodesButton.Content = showSquashCodes ? "Codes: on" : "Codes: off";
        ControlCodesButton.Background = showSquashCodes
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;

        bool showBroadcastCodes = _sessionState.ShowBroadcastControlCodes ?? legacyShowCodes;
        BroadcastGrid.ShowControlCodes = showBroadcastCodes;
        BroadcastControlCodesButton.Content = showBroadcastCodes ? "Codes: on" : "Codes: off";
        BroadcastControlCodesButton.Background = showBroadcastCodes
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;

        bool showSquashSelectionBytes = _sessionState.ShowSquashSelectionBytes ?? false;
        SquashGrid.ShowSelectionBytes = showSquashSelectionBytes;
        SelectionBytesButton.Content = showSquashSelectionBytes ? "Bytes: on" : "Bytes: off";
        SelectionBytesButton.Background = showSquashSelectionBytes
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;

        bool showBroadcastSelectionBytes = _sessionState.ShowBroadcastSelectionBytes ?? false;
        BroadcastGrid.ShowSelectionBytes = showBroadcastSelectionBytes;
        BroadcastSelectionBytesButton.Content = showBroadcastSelectionBytes ? "Bytes: on" : "Bytes: off";
        BroadcastSelectionBytesButton.Background = showBroadcastSelectionBytes
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;

        bool showSquashDiacritics = _sessionState.ShowSquashDiacritics ?? false;
        SquashGrid.ShowDiacriticMarkers = showSquashDiacritics;
        DiacriticsButton.Content = showSquashDiacritics ? "Diacritics: on" : "Diacritics: off";
        DiacriticsButton.Background = showSquashDiacritics
            ? new SolidColorBrush(Color.Parse("#7A2830"))
            : null;

        bool showBroadcastDiacritics = _sessionState.ShowBroadcastDiacritics ?? false;
        BroadcastGrid.ShowDiacriticMarkers = showBroadcastDiacritics;
        BroadcastDiacriticsButton.Content = showBroadcastDiacritics ? "Diacritics: on" : "Diacritics: off";
        BroadcastDiacriticsButton.Background = showBroadcastDiacritics
            ? new SolidColorBrush(Color.Parse("#7A2830"))
            : null;

        bool suppressFlash = _sessionState.SuppressFlash ?? false;
        SquashGrid.SuppressFlash = suppressFlash;
        BroadcastGrid.SuppressFlash = suppressFlash;
        SuppressFlashMenuItem.IsChecked = suppressFlash;
        if (_nativeSuppressFlashMenuItem is not null)
            _nativeSuppressFlashMenuItem.IsChecked = suppressFlash;

        bool revealConcealed = _sessionState.RevealConcealed ?? false;
        SquashGrid.RevealConcealed = revealConcealed;
        BroadcastGrid.RevealConcealed = revealConcealed;
        RevealConcealedMenuItem.IsChecked = revealConcealed;
        if (_nativeRevealConcealedMenuItem is not null)
            _nativeRevealConcealedMenuItem.IsChecked = revealConcealed;

        SetFastextCrcToolbarVisibility(
            _sessionState.ShowFastextCrcToolbar ?? true,
            saveSession: false);
        SetToolbarOnBottom(_sessionState.ToolbarOnBottom ?? false, saveSession: false);
        SetDisableLiveVbiVideoPreview(
            _sessionState.DisableLiveVbiVideoPreview ?? false,
            saveSession: false);
        SetLinkPaneNavigation(
            _sessionState.LinkPaneNavigation ?? false,
            saveSession: false);
        SetLinkDoubleHeightCells(
            _sessionState.LinkDoubleHeightCells ?? true,
            saveSession: false);
    }

    private void OnColorClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button
            || !int.TryParse(button.Tag?.ToString(), out int colorCode)
            || colorCode is < 0 or > 7)
            return;

        InsertControlCodeAtSelection((byte)(colorCode + (_mosaicColorMode ? 0x10 : 0x00)));
    }

    private void OnInsertControlCodeClicked(object? sender, RoutedEventArgs e)
    {
        object? parameter = sender switch
        {
            MenuItem item => item.CommandParameter,
            NativeMenuItem item => item.CommandParameter,
            _ => null,
        };
        if (int.TryParse(parameter?.ToString(), out int code) && code is >= 0 and <= 0x1F)
            InsertControlCodeAtSelection((byte)code);
    }

    private void OnBackgroundAttributeClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedSquashCell() is not { } cell) return;
        InsertControlCodeAtSelection(cell.Background == TeletextColor.Black ? (byte)0x1D : (byte)0x1C);
    }

    private void OnFlashAttributeClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedSquashCell() is not { } cell) return;
        InsertControlCodeAtSelection(cell.Flash ? (byte)0x09 : (byte)0x08);
    }

    private void OnHeightAttributeClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedSquashCell() is not { } cell) return;
        byte code = (cell.DoubleHeight, cell.DoubleWidth) switch
        {
            (false, false) => 0x0D,
            (false, true) => 0x0F,
            (true, false) => 0x0C,
            _ => 0x0E,
        };
        InsertControlCodeAtSelection(code);
    }

    private void OnWidthAttributeClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedSquashCell() is not { } cell) return;
        byte code = (cell.DoubleHeight, cell.DoubleWidth) switch
        {
            (false, false) => 0x0E,
            (true, false) => 0x0F,
            (false, true) => 0x0C,
            _ => 0x0D,
        };
        InsertControlCodeAtSelection(code);
    }

    private void OnMosaicShapeAttributeClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedSquashCell() is not { } cell) return;
        InsertControlCodeAtSelection(cell.MosaicSeparated ? (byte)0x19 : (byte)0x1A);
    }

    private void OnHoldMosaicAttributeClicked(object? sender, RoutedEventArgs e)
    {
        if (GetSelectedSquashCell() is not { } cell) return;
        InsertControlCodeAtSelection(cell.HoldMosaics ? (byte)0x1F : (byte)0x1E);
    }

    private Cell? GetSelectedSquashCell()
    {
        if (SquashGrid.Page is not { } page) return null;
        int x = SquashGrid.SelectedColumn;
        int y = SquashGrid.SelectedRow;
        return x is >= 0 and < 40 && y is >= 0 and < 25 ? page.Grid[x, y] : null;
    }

    private void InsertControlCodeAtSelection(byte controlCode)
    {
        if (BroadcastPaneGrid.IsVisible && !SquashPaneGrid.IsVisible)
        {
            _ = WarnBroadcastReadOnlyAsync();
            return;
        }

        if (SquashGrid.Page is not { } page) return;
        int x = SquashGrid.SelectedColumn;
        int y = SquashGrid.SelectedRow;
        if (x is < 0 or >= 40 || y is < 0 or >= 25 || (y == 0 && x < 8))
        {
            PlaySystemErrorSound();
            return;
        }

        EnsurePageHistory(page);
        byte[] raw = page.RawRows[y] is { } existing
            ? (byte[])existing.Clone()
            : CreateBlankPacket(page, y);
        raw[2 + x] = WithOddParity(controlCode);
        PageAssembler.ApplyRow(page, y, raw);
        CommitPageEdit(page);
        SquashGrid.InvalidateVisual();

        if (x < 39)
            SquashGrid.MoveSelectionTo(x + 1, y);
        else
            UpdateCellAwareToolbar();
    }

    private void UpdateCellAwareToolbar()
    {
        if (GetSelectedSquashCell() is not { } cell) return;

        bool blackBackground = cell.Background == TeletextColor.Black;
        BackgroundAttributeIcon.Source = GetToolbarIcon(
            blackBackground ? "new-background" : "black-background");
        ToolTip.SetTip(BackgroundAttributeButton, blackBackground ? "New background" : "Black background");

        FlashAttributeIcon.Source = GetToolbarIcon(cell.Flash ? "steady" : "flash");
        ToolTip.SetTip(FlashAttributeButton, cell.Flash ? "Steady" : "Flash");
        HeightAttributeIcon.Source = GetToolbarIcon(
            cell.DoubleHeight ? "normal-height" : "double-height");
        HeightAttributeButton.Background = cell.DoubleHeight
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;
        ToolTip.SetTip(
            HeightAttributeButton,
            cell.DoubleHeight ? "Disable double height" : "Enable double height");
        WidthAttributeIcon.Source = GetToolbarIcon(
            cell.DoubleWidth ? "normal-width" : "double-width");
        WidthAttributeButton.Background = cell.DoubleWidth
            ? new SolidColorBrush(Color.Parse("#296A43"))
            : null;
        ToolTip.SetTip(
            WidthAttributeButton,
            cell.DoubleWidth ? "Disable double width" : "Enable double width");

        MosaicShapeAttributeIcon.Source = GetToolbarIcon(
            cell.MosaicSeparated ? "mosaic-contiguous" : "mosaic-separated");
        ToolTip.SetTip(
            MosaicShapeAttributeButton,
            cell.MosaicSeparated ? "Contiguous mosaics" : "Separated mosaics");
        HoldMosaicAttributeIcon.Source = GetToolbarIcon(
            cell.HoldMosaics ? "release-mosaics" : "hold-mosaics");
        ToolTip.SetTip(HoldMosaicAttributeButton, cell.HoldMosaics ? "Release mosaics" : "Hold mosaics");
    }

    private Bitmap GetToolbarIcon(string name)
    {
        if (_toolbarIconBitmaps.TryGetValue(name, out Bitmap? bitmap))
            return bitmap;

        using Stream stream = AssetLoader.Open(
            new Uri($"avares://TeletextRecoveReese/Assets/Icons/{name}.png"));
        bitmap = new Bitmap(stream);
        _toolbarIconBitmaps.Add(name, bitmap);
        return bitmap;
    }

    private async Task<IStorageFolder?> GetLastUsedFolderAsync(IStorageProvider storageProvider)
    {
        string? path = _sessionState.LastUsedFolderPath;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return null;

        try
        {
            return await storageProvider.TryGetFolderFromPathAsync(new Uri(Path.GetFullPath(path)));
        }
        catch
        {
            // A removed drive or an inaccessible directory should never prevent
            // the platform picker from opening at its normal default location.
            return null;
        }
    }

    private void RememberPickerFolder(IStorageItem item)
    {
        if (!item.Path.IsFile) return;

        string path = item.Path.LocalPath;
        string? directory = item is IStorageFolder
            ? path
            : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;

        _sessionState.LastUsedFolderPath = directory;
        SaveSessionState();
    }

    private async Task<IReadOnlyList<IStorageFile>> OpenFilePickerRememberingFolderAsync(
        IStorageProvider storageProvider,
        FilePickerOpenOptions options)
    {
        using IStorageFolder? startFolder = await GetLastUsedFolderAsync(storageProvider);
        options.SuggestedStartLocation ??= startFolder;
        IReadOnlyList<IStorageFile> files = await storageProvider.OpenFilePickerAsync(options);
        if (files.Count > 0) RememberPickerFolder(files[0]);
        return files;
    }

    private Task<IReadOnlyList<IStorageFile>> OpenFilePickerRememberingFolderAsync(
        FilePickerOpenOptions options) =>
        OpenFilePickerRememberingFolderAsync(StorageProvider, options);

    private async Task<IStorageFile?> SaveFilePickerRememberingFolderAsync(
        FilePickerSaveOptions options,
        TopLevel? owner = null)
    {
        IStorageProvider storageProvider = (owner ?? this).StorageProvider;
        using IStorageFolder? startFolder = await GetLastUsedFolderAsync(storageProvider);
        options.SuggestedStartLocation ??= startFolder;
        IStorageFile? file = await storageProvider.SaveFilePickerAsync(options);
        if (file is not null) RememberPickerFolder(file);
        return file;
    }

    private async Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerRememberingFolderAsync(
        FolderPickerOpenOptions options)
    {
        using IStorageFolder? startFolder = await GetLastUsedFolderAsync(StorageProvider);
        options.SuggestedStartLocation ??= startFolder;
        IReadOnlyList<IStorageFolder> folders = await StorageProvider.OpenFolderPickerAsync(options);
        if (folders.Count > 0) RememberPickerFolder(folders[0]);
        return folders;
    }

    private void LoadSessionState()
    {
        try
        {
            if (File.Exists(_sessionStatePath))
            {
                string json = File.ReadAllText(_sessionStatePath);
                _sessionState = JsonSerializer.Deserialize<SessionState>(json) ?? new SessionState();
            }
        }
        catch
        {
            _sessionState = new SessionState();
        }

        if (_sessionState.CapturePresetDefaultsVersion < 1)
        {
            // Move saved copies of the old default to the relaxed detection
            // threshold once, preserving other manually configured values.
            foreach (CaptureCardPreset preset in _sessionState.CustomCaptureCardPresets ?? [])
                if (preset.CriFcConfidenceThreshold == 0.35)
                    preset.CriFcConfidenceThreshold = 0.20;
            _sessionState.CapturePresetDefaultsVersion = 1;
        }

        if (_sessionState.CapturePresetDefaultsVersion < 2)
        {
            // USB captures need a wider start window to tolerate horizontal jitter.
            foreach (CaptureCardPreset preset in _sessionState.CustomCaptureCardPresets ?? [])
                if (string.Equals(preset.Interface, "USB", StringComparison.OrdinalIgnoreCase)
                    && preset.LineStartEnd < 60 && preset.LineLength >= 60)
                    preset.LineStartEnd = 60;
            _sessionState.CapturePresetDefaultsVersion = 2;
        }
    }

    private async Task RestoreSessionFilesAsync()
    {
        if (_sessionState.SquashFilePath is { } squashPath && File.Exists(squashPath))
        {
            try
            {
                await using var stream = File.OpenRead(squashPath);
                await LoadSquashStreamAsync(stream, squashPath);
            }
            catch { }
        }

        if (_sessionState.BroadcastFilePath is { } broadcastPath && File.Exists(broadcastPath))
        {
            try
            {
                await using var stream = File.OpenRead(broadcastPath);
                await LoadBroadcastStreamAsync(stream, broadcastPath);
                if (_sessionState.BroadcastRangeStartPacket is { } rangeStart
                    && _sessionState.BroadcastRangeEndPacketExclusive is { } rangeEnd
                    && _sessionState.BroadcastRangeEndSampleHeaderPacket is { } endHeader
                    && rangeStart >= 0
                    && rangeEnd > rangeStart
                    && rangeEnd <= _broadcastPackets.Count
                    && endHeader >= rangeStart
                    && endHeader < rangeEnd)
                {
                    _broadcastRangeStartPacket = rangeStart;
                    _broadcastRangeEndPacketExclusive = rangeEnd;
                    _broadcastRangeEndSampleHeaderPacket = endHeader;
                    ReindexActiveBroadcastRange();
                }
            }
            catch { }
        }

        if (_sessionState.SquashMagazine is { } squashMagazine
            && _sessionState.SquashPage is { } squashPage
            && _sessionState.SquashSubpage is { } squashSubpage
            && _squashStore.GetInstances(squashMagazine, squashPage, squashSubpage).Count > 0)
        {
            SelectSquashAddress((squashMagazine, squashPage, squashSubpage));
        }

        if (_sessionState.BroadcastMagazine is { } broadcastMagazine
            && _sessionState.BroadcastPage is { } broadcastPage
            && _sessionState.BroadcastSubpage is { } broadcastSubpage
            && _store.GetInstances(broadcastMagazine, broadcastPage, broadcastSubpage).Count > 0)
        {
            SelectBroadcastAddress(
                (broadcastMagazine, broadcastPage, broadcastSubpage),
                _sessionState.BroadcastVersion ?? 0);
        }
    }

    private async Task RememberFileAsync(string? path, bool broadcast)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        if (broadcast)
        {
            _sessionState.BroadcastFilePath = path;
            CaptureBroadcastRangeSessionState();
        }
        else
            _sessionState.SquashFilePath = path;

        AddOrUpdateRecentFile(path, broadcast);

        try
        {
            await SaveSessionStateAsync();
        }
        catch { }
    }

    private void AddOrUpdateRecentFile(string path, bool broadcast)
    {
        _sessionState.RecentFiles ??= new List<RecentFileEntry>();
        RecentFileEntry? existing = _sessionState.RecentFiles.FirstOrDefault(entry =>
            string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) _sessionState.RecentFiles.Remove(existing);
        var entry = existing ?? new RecentFileEntry { Path = path };
        entry.BroadcastPane = broadcast;
        entry.VideoBookmarks ??= new List<VideoBookmarkEntry>();
        CaptureRecentFilePosition(entry);
        EnsureDefaultIndexBookmark(entry, broadcast);
        _sessionState.RecentFiles.Insert(0, entry);
        if (_sessionState.RecentFiles.Count > 10)
            _sessionState.RecentFiles.RemoveRange(10, _sessionState.RecentFiles.Count - 10);
        RebuildOpenRecentMenus();
        UpdateVideoBookmarkUi();
    }

    private void EnsureDefaultIndexBookmark(RecentFileEntry entry, bool broadcast)
    {
        if (broadcast) return;
        List<int> indexSubpages = _squashStore.GetKnownSubpages(1, 0x00).ToList();
        if (indexSubpages.Count == 0)
        {
            entry.PageBookmarksInitialized = true;
            return;
        }

        int firstSubpage = indexSubpages[0];
        VideoBookmarkEntry? existingIndex = entry.VideoBookmarks.FirstOrDefault(bookmark =>
            bookmark.Magazine == 1 && bookmark.Page == 0
            && string.Equals(bookmark.Name, "Index", StringComparison.OrdinalIgnoreCase));
        if (existingIndex is not null)
            existingIndex.Subpage = firstSubpage;
        else if (!entry.PageBookmarksInitialized)
        {
            entry.VideoBookmarks.Add(new VideoBookmarkEntry
            {
                Magazine = 1,
                Page = 0,
                Subpage = firstSubpage,
                Name = "Index",
            });
        }
        entry.PageBookmarksInitialized = true;
    }

    private void CaptureRecentFilePositions()
    {
        if (_sessionState.RecentFiles is null) return;
        foreach (RecentFileEntry entry in _sessionState.RecentFiles)
            CaptureRecentFilePosition(entry);
    }

    private void CaptureRecentFilePosition(RecentFileEntry entry)
    {
        if (entry.BroadcastPane
            && !string.IsNullOrWhiteSpace(_broadcastFilePath)
            && string.Equals(entry.Path, _broadcastFilePath, StringComparison.OrdinalIgnoreCase)
            && TryGetBroadcastAddress(out var broadcastAddress))
        {
            entry.Magazine = broadcastAddress.magazine;
            entry.Page = broadcastAddress.page;
            entry.Subpage = broadcastAddress.subpage;
            entry.Version = Math.Max(VersionComboBox.SelectedIndex, 0);
        }
        else if (!entry.BroadcastPane
                 && !string.IsNullOrWhiteSpace(_squashFilePath)
                 && string.Equals(entry.Path, _squashFilePath, StringComparison.OrdinalIgnoreCase)
                 && TryGetSquashAddress(out var squashAddress))
        {
            entry.Magazine = squashAddress.magazine;
            entry.Page = squashAddress.page;
            entry.Subpage = squashAddress.subpage;
            entry.Version = null;
        }
    }

    private void RebuildOpenRecentMenus()
    {
        _sessionState.RecentFiles ??= new List<RecentFileEntry>();
        OpenRecentMenuItem.Items.Clear();
        NativeMenu? nativeMenu = _nativeOpenRecentMenuItem?.Menu;
        nativeMenu?.Items.Clear();

        foreach (RecentFileEntry entry in _sessionState.RecentFiles.Take(10))
        {
            string pane = entry.BroadcastPane ? "Full broadcast" : "Squashed/single";
            string label = $"{Path.GetFileName(entry.Path)} — {pane}";
            var item = new MenuItem { Header = label, Tag = entry };
            item.Click += OnOpenRecentClicked;
            OpenRecentMenuItem.Items.Add(item);

            var nativeItem = new NativeMenuItem { Header = label };
            nativeItem.Click += async (_, _) => await OpenRecentFileAsync(entry);
            nativeMenu?.Items.Add(nativeItem);
        }

        bool hasItems = _sessionState.RecentFiles.Count > 0;
        OpenRecentMenuItem.IsEnabled = hasItems;
        if (_nativeOpenRecentMenuItem is not null)
        {
            _nativeOpenRecentMenuItem.IsEnabled = hasItems;
        }
    }

    private async void OnOpenRecentClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RecentFileEntry entry })
            await OpenRecentFileAsync(entry);
    }

    private async Task OpenRecentFileAsync(RecentFileEntry entry)
    {
        CaptureRecentFilePositions();
        if (!File.Exists(entry.Path))
        {
            _sessionState.RecentFiles.Remove(entry);
            RebuildOpenRecentMenus();
            SaveSessionState();
            await ShowMessageAsync("Open recent", "The selected file no longer exists and was removed from Open recent.");
            return;
        }

        try
        {
            await using var stream = File.OpenRead(entry.Path);
            bool actualBroadcast = entry.BroadcastPane;
            if (entry.BroadcastPane)
                await LoadBroadcastStreamAsync(stream, entry.Path);
            else
                actualBroadcast = await LoadSquashStreamAsync(stream, entry.Path);

            if (entry.Magazine is { } magazine && entry.Page is { } page && entry.Subpage is { } subpage)
            {
                if (actualBroadcast && _store.GetInstances(magazine, page, subpage).Count > 0)
                    SelectBroadcastAddress((magazine, page, subpage), entry.Version ?? 0);
                else if (!actualBroadcast && _squashStore.GetInstances(magazine, page, subpage).Count > 0)
                    SelectSquashAddress((magazine, page, subpage));
            }

            await RememberFileAsync(entry.Path, actualBroadcast);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not open recent file", ex.Message);
        }
    }

    private void CaptureSessionSelection()
    {
        CaptureRecentFilePositions();
        _sessionState.ShowX26EnhancementsSidebar = _showX26EnhancementsSidebar;
        _sessionState.ShowSquashControlCodes = SquashGrid.ShowControlCodes;
        _sessionState.ShowBroadcastControlCodes = BroadcastGrid.ShowControlCodes;
        _sessionState.ShowSquashSelectionBytes = SquashGrid.ShowSelectionBytes;
        _sessionState.ShowBroadcastSelectionBytes = BroadcastGrid.ShowSelectionBytes;
        _sessionState.ShowSquashDiacritics = SquashGrid.ShowDiacriticMarkers;
        _sessionState.ShowBroadcastDiacritics = BroadcastGrid.ShowDiacriticMarkers;
        _sessionState.SuppressFlash = SquashGrid.SuppressFlash;
        _sessionState.RevealConcealed = SquashGrid.RevealConcealed;
        _sessionState.ShowFastextCrcToolbar = FastextCrcToolbarMenuItem.IsChecked;
        _sessionState.ToolbarOnBottom = ToolbarOnBottomMenuItem.IsChecked;
        CaptureBroadcastRangeSessionState();

        if (!string.IsNullOrWhiteSpace(_squashFilePath)
            && TryGetSquashAddress(out var squashAddress))
        {
            _sessionState.SquashMagazine = squashAddress.magazine;
            _sessionState.SquashPage = squashAddress.page;
            _sessionState.SquashSubpage = squashAddress.subpage;
        }

        if (!string.IsNullOrWhiteSpace(_broadcastFilePath)
            && TryGetBroadcastAddress(out var broadcastAddress))
        {
            _sessionState.BroadcastMagazine = broadcastAddress.magazine;
            _sessionState.BroadcastPage = broadcastAddress.page;
            _sessionState.BroadcastSubpage = broadcastAddress.subpage;
            _sessionState.BroadcastVersion = Math.Max(VersionComboBox.SelectedIndex, 0);
        }
        SaveSessionPagePreviews();
    }

    private void SaveSessionState()
    {
        try
        {
            string? directory = Path.GetDirectoryName(_sessionStatePath);
            if (directory is not null) Directory.CreateDirectory(directory);
            string json = JsonSerializer.Serialize(_sessionState, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_sessionStatePath, json);
        }
        catch { }
    }

    private async Task SaveSessionStateAsync()
    {
        string? directory = Path.GetDirectoryName(_sessionStatePath);
        if (directory is not null) Directory.CreateDirectory(directory);
        string json = JsonSerializer.Serialize(_sessionState, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(_sessionStatePath, json);
    }

    private void OnBroadcastPreviousClicked(object? sender, RoutedEventArgs e) => NavigateBroadcast(-1);
    private void OnBroadcastNextClicked(object? sender, RoutedEventArgs e) => NavigateBroadcast(1);
    private void OnSquashPreviousClicked(object? sender, RoutedEventArgs e) => NavigateSquash(-1);
    private void OnSquashNextClicked(object? sender, RoutedEventArgs e) => NavigateSquash(1);
    private void OnPreviousPageShortcutClicked(object? sender, RoutedEventArgs e) => NavigateActivePane(-1);
    private void OnNextPageShortcutClicked(object? sender, RoutedEventArgs e) => NavigateActivePane(1);
    private void OnNativePreviousPageShortcutClicked(object? sender, EventArgs e) => NavigateActivePane(-1);
    private void OnNativeNextPageShortcutClicked(object? sender, EventArgs e) => NavigateActivePane(1);

    private async void OnSelectBroadcastSampleRangeClicked(object? sender, RoutedEventArgs e) =>
        await ShowBroadcastSampleRangeDialogAsync();

    private async void OnNativeSelectBroadcastSampleRangeClicked(object? sender, EventArgs e) =>
        await ShowBroadcastSampleRangeDialogAsync();

    private sealed record BroadcastSample(PageInstance Instance, int HeaderPacketIndex);

    private List<BroadcastSample> GetBroadcastSamples()
    {
        var fullStore = new PageStore();
        var indexer = new BroadcastPacketIndexer(fullStore);
        for (int index = 0; index < _broadcastPackets.Count; index++)
            indexer.Feed(_broadcastPackets[index], index);
        indexer.FinalizeAll();
        return fullStore.AllInstances
        .Select(instance => new BroadcastSample(instance, instance.BroadcastRowPacketIndices[0]))
        .Where(sample => sample.HeaderPacketIndex >= 0)
        .OrderBy(sample => sample.HeaderPacketIndex)
        .ToList();
    }

    private (int Start, int EndExclusive) GetBroadcastPacketRange(
        IReadOnlyList<BroadcastSample> samples,
        int startSample,
        int endSample)
    {
        int start = samples[startSample].HeaderPacketIndex;
        int end = start + 1;
        for (int sampleIndex = startSample; sampleIndex <= endSample; sampleIndex++)
        {
            foreach (int packetIndex in samples[sampleIndex].Instance.BroadcastRowPacketIndices)
            {
                if (packetIndex >= 0)
                    end = Math.Max(end, packetIndex + 1);
            }
        }
        return (Math.Clamp(start, 0, _broadcastPackets.Count),
            Math.Clamp(end, start + 1, _broadcastPackets.Count));
    }

    private async Task ShowBroadcastSampleRangeDialogAsync()
    {
        List<BroadcastSample> samples = GetBroadcastSamples();
        if (!_broadcastFileOpen || samples.Count == 0)
        {
            await ShowMessageAsync("Select full broadcast sample range",
                "Open a full broadcast capture first.");
            return;
        }

        bool hadAddress = TryGetBroadcastAddress(out var originalAddress);
        int originalVersion = Math.Max(VersionComboBox.SelectedIndex, 0);
        int startIndex = Math.Max(0, samples.FindIndex(sample =>
            sample.HeaderPacketIndex >= _broadcastRangeStartPacket));
        int endHeader = _broadcastRangeEndSampleHeaderPacket ?? samples[^1].HeaderPacketIndex;
        int endIndex = samples.FindLastIndex(sample => sample.HeaderPacketIndex <= endHeader);
        if (endIndex < startIndex) endIndex = startIndex;
        var rangeSlider = new BroadcastRangeSlider
        {
            Minimum = 0,
            Maximum = samples.Count - 1,
            UpperValue = endIndex,
            LowerValue = startIndex,
        };
        var startText = new TextBlock();
        var endText = new TextBlock();
        var rangeText = new TextBlock { Foreground = Brushes.LightGray };
        var saveButton = new Button { Content = "Save selected sample range…", MinWidth = 210 };
        var cancelButton = new Button { Content = "Cancel", MinWidth = 90, IsCancel = true };
        var applyButton = new Button { Content = "Apply range", MinWidth = 110 };
        var dialog = new Window
        {
            Title = "Select full broadcast sample range",
            Width = 720,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Choose the first and last captured page sample. Moving either slider previews that decoded sample in the full broadcast pane.",
                        TextWrapping = TextWrapping.Wrap,
                    },
                    startText,
                    rangeSlider,
                    endText,
                    rangeText,
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                        ColumnSpacing = 10,
                        Children =
                        {
                            saveButton,
                            cancelButton,
                            applyButton,
                        },
                    },
                },
            },
        };
        Grid.SetColumn(saveButton, 0);
        Grid.SetColumn(cancelButton, 1);
        Grid.SetColumn(applyButton, 2);

        string DescribeSample(int index)
        {
            BroadcastSample sample = samples[index];
            return $"Sample {index + 1:N0} of {samples.Count:N0}  ·  "
                + $"page {sample.Instance.Magazine}{sample.Instance.PageNumber:X2}/"
                + $"{sample.Instance.Subpage:X4}  ·  packet {sample.HeaderPacketIndex + 1:N0}";
        }

        void UpdateRangeText()
        {
            (int start, int endExclusive) = GetBroadcastPacketRange(samples, startIndex, endIndex);
            startText.Text = "Start: " + DescribeSample(startIndex);
            endText.Text = "End: " + DescribeSample(endIndex);
            rangeText.Text = $"Selected {endIndex - startIndex + 1:N0} samples and "
                + $"{endExclusive - start:N0} packet slots.";
        }

        void PreviewSample(int index)
        {
            PageInstance instance = samples[index].Instance;
            SelectBroadcastAddress(
                (instance.Magazine, instance.PageNumber, instance.Subpage),
                instance.VersionIndex,
                persistRecentPosition: false);
        }

        rangeSlider.RangeChanged += lowerThumbMoved =>
        {
            startIndex = rangeSlider.LowerValue;
            endIndex = rangeSlider.UpperValue;
            UpdateRangeText();
            PreviewSample(lowerThumbMoved ? startIndex : endIndex);
        };
        saveButton.Click += async (_, _) =>
        {
            (int start, int endExclusive) = GetBroadcastPacketRange(samples, startIndex, endIndex);
            await SaveBroadcastPacketRangeAsync(start, endExclusive);
        };
        cancelButton.Click += (_, _) => dialog.Close(false);
        applyButton.Click += (_, _) => dialog.Close(true);

        UpdateRangeText();
        bool apply = await dialog.ShowDialog<bool>(this);
        if (!apply)
        {
            if (hadAddress)
                SelectBroadcastAddress(originalAddress, originalVersion, persistRecentPosition: false);
            return;
        }

        (int rangeStart, int rangeEndExclusive) =
            GetBroadcastPacketRange(samples, startIndex, endIndex);
        await ApplyBroadcastPacketRangeAsync(
            rangeStart,
            rangeEndExclusive,
            samples[endIndex].HeaderPacketIndex);
    }

    private async Task SaveBroadcastPacketRangeAsync(int start, int endExclusive)
    {
        var selectedPackets = _broadcastPackets.GetRange(start, endExclusive - start);
        TeletextStreamIdentity identity = AnalyzeTeletextStreamIdentity(selectedPackets);
        IStorageFile? destination = await SaveFilePickerRememberingFolderAsync(
            new FilePickerSaveOptions
            {
                Title = "Save selected full broadcast sample range",
                SuggestedFileName = SuggestedTeletextFileName(
                    identity,
                    $"broadcast-sample-range-{DateTime.Now:yyyyMMdd-HHmmss}.t42",
                    prefix: "range"),
                DefaultExtension = "t42",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Raw Teletext packet stream")
                    {
                        Patterns = new[] { "*.t42" },
                    },
                },
            });
        if (destination is null) return;
        if (!destination.Path.IsFile)
        {
            await ShowMessageAsync("Save selected sample range",
                "The selected destination is not a local file.");
            return;
        }

        try
        {
            await using var output = new FileStream(destination.Path.LocalPath,
                FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            foreach (byte[] packet in selectedPackets)
                await output.WriteAsync(packet);
            await output.FlushAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not save selected sample range", ex.Message);
        }
    }

    private async Task ApplyBroadcastPacketRangeAsync(
        int start,
        int endExclusive,
        int endSampleHeaderPacket)
    {
        _broadcastRangeStartPacket = start;
        _broadcastRangeEndPacketExclusive = endExclusive;
        _broadcastRangeEndSampleHeaderPacket = endSampleHeaderPacket;
        CaptureBroadcastRangeSessionState();
        ReindexActiveBroadcastRange();
        await Task.Yield();
    }

    private void ReindexActiveBroadcastRange()
    {
        int start = Math.Clamp(_broadcastRangeStartPacket, 0, _broadcastPackets.Count);
        int endExclusive = Math.Clamp(
            _broadcastRangeEndPacketExclusive ?? _broadcastPackets.Count,
            start,
            _broadcastPackets.Count);

        StopFlashRoll();
        _decodedBroadcastInstance = null;
        _broadcastEnhancementsScanned.Clear();
        _broadcastFastextScanned.Clear();
        _store.Clear();
        int endSampleHeader = _broadcastRangeEndSampleHeaderPacket ?? int.MaxValue;
        List<BroadcastSample> allSamples = GetBroadcastSamples();
        List<BroadcastSample> activeSamples = allSamples
            .Where(sample => sample.HeaderPacketIndex >= start
                && sample.HeaderPacketIndex <= endSampleHeader)
            .ToList();
        foreach (BroadcastSample sample in activeSamples)
            _store.AddInstance(sample.Instance);

        BroadcastGrid.Page = null;
        PopulatePageCombo();
        BroadcastFilePathText.Text = FormatFileFooter(
            _broadcastFilePath, _store.TotalInstanceCount)
            + $" — Active sample range: {activeSamples.Count:N0} of {allSamples.Count:N0}";
        UpdateWorkspacePaneVisibility();
        UpdateNavigationButtons();
        UpdateG0SubsetMenuChecks();
        UpdateWindowAndPaneTitles();
        SaveSessionState();
    }

    private void ResetBroadcastSampleRange()
    {
        _broadcastRangeStartPacket = 0;
        _broadcastRangeEndPacketExclusive = null;
        _broadcastRangeEndSampleHeaderPacket = null;
    }

    private void CaptureBroadcastRangeSessionState()
    {
        if (_broadcastRangeEndSampleHeaderPacket is null)
        {
            _sessionState.BroadcastRangeStartPacket = null;
            _sessionState.BroadcastRangeEndPacketExclusive = null;
            _sessionState.BroadcastRangeEndSampleHeaderPacket = null;
            return;
        }

        _sessionState.BroadcastRangeStartPacket = _broadcastRangeStartPacket;
        _sessionState.BroadcastRangeEndPacketExclusive = _broadcastRangeEndPacketExclusive;
        _sessionState.BroadcastRangeEndSampleHeaderPacket =
            _broadcastRangeEndSampleHeaderPacket;
    }

    private void NavigateActivePane(int direction)
    {
        if (IsActiveGrid() == BroadcastGrid)
            NavigateBroadcast(direction);
        else if (IsActiveGrid() == SquashGrid)
            NavigateSquash(direction);
    }

    private void NavigateBroadcast(int direction)
    {
        var addresses = _store.GetKnownAddresses().ToList();
        if (!TryGetBroadcastAddress(out var current) || addresses.Count == 0) return;
        int index = addresses.FindIndex(address => address == current);
        int target = index + direction;
        if (index < 0 || target < 0 || target >= addresses.Count) return;
        SelectBroadcastAddress(addresses[target], versionIndex: 0);
    }

    private void NavigateSquash(int direction)
    {
        var addresses = _squashStore.GetKnownAddresses().ToList();
        if (!TryGetSquashAddress(out var current) || addresses.Count == 0) return;
        int index = addresses.FindIndex(address => address == current);
        int target = index + direction;
        if (index < 0 || target < 0 || target >= addresses.Count) return;
        SelectSquashAddress(addresses[target]);
    }

    private TeletextPage GetBroadcastPage(PageInstance instance)
    {
        if (!ReferenceEquals(_decodedBroadcastInstance, instance))
        {
            if (_decodedBroadcastInstance?.Page is { } previous)
            {
                _broadcastEnhancementsScanned.Remove(previous);
                _broadcastFastextScanned.Remove(previous);
                _decodedBroadcastInstance.Page = null!;
            }
            _decodedBroadcastInstance = instance;
        }

        if (instance.Page is { } page) return page;
        page = new TeletextPage
        {
            Magazine = instance.Magazine,
            PageNumber = instance.PageNumber,
            SubPage = instance.Subpage,
        };
        for (int row = 0; row < 26; row++)
        {
            int packetIndex = instance.BroadcastRowPacketIndices[row];
            if (packetIndex >= 0 && packetIndex < _broadcastPackets.Count)
                PageAssembler.ApplyRow(page, row, _broadcastPackets[packetIndex], packetIndex);
        }
        instance.Page = page;
        return page;
    }

    private void SelectBroadcastAddress(
        (int magazine, int page, int subpage) address,
        int versionIndex,
        bool persistRecentPosition = true)
    {
        StopFlashRoll();
        var instances = _store.GetInstances(address.magazine, address.page, address.subpage);
        if (instances.Count == 0) return;
        versionIndex = Math.Clamp(versionIndex, 0, instances.Count - 1);

        _suppressComboEvents = true;
        MagazineComboBox.SelectedItem = address.magazine.ToString();
        PageNumberComboBox.Items.Clear();
        foreach (var page in _store.GetKnownPageNumbers(address.magazine))
            PageNumberComboBox.Items.Add(FormatPageNumberLabel(page));
        PageNumberComboBox.SelectedItem = FormatPageNumberLabel(address.page);
        SubpageComboBox.Items.Clear();
        foreach (var subpage in _store.GetKnownSubpages(address.magazine, address.page))
            SubpageComboBox.Items.Add(FormatSubpageLabel(subpage));
        SubpageComboBox.SelectedItem = FormatSubpageLabel(address.subpage);
        VersionComboBox.Items.Clear();
        for (int i = 0; i < instances.Count; i++)
            VersionComboBox.Items.Add($"v{i}");
        VersionComboBox.SelectedIndex = versionIndex;
        var selectedPage = GetBroadcastPage(instances[versionIndex]);
        PrepareBroadcastPageForDisplay(selectedPage);
        BroadcastGrid.Page = selectedPage;
        UpdateFastextToolbars();
        _suppressComboEvents = false;
        UpdateBroadcastVersionButtons();
        UpdateNavigationButtons();
        UpdateVideoBookmarkUi();
        if (persistRecentPosition)
            CaptureRecentFilePositions();
        LinkNavigationFromBroadcast(address);
    }

    private void SelectSquashAddress((int magazine, int page, int subpage) address)
    {
        var instances = _squashStore.GetInstances(address.magazine, address.page, address.subpage);
        if (instances.Count == 0) return;

        _suppressComboEvents = true;
        SquashMagazineComboBox.SelectedItem = address.magazine.ToString();
        SquashPageNumberComboBox.Items.Clear();
        foreach (var page in _squashStore.GetKnownPageNumbers(address.magazine))
            SquashPageNumberComboBox.Items.Add(FormatPageNumberLabel(page));
        SquashPageNumberComboBox.SelectedItem = FormatPageNumberLabel(address.page);
        SquashSubpageComboBox.Items.Clear();
        foreach (var subpage in _squashStore.GetKnownSubpages(address.magazine, address.page))
            SquashSubpageComboBox.Items.Add(FormatSubpageLabel(subpage));
        SquashSubpageComboBox.SelectedItem = FormatSubpageLabel(address.subpage);
        _squashPage = instances[0].Page;
        ApplyFileG0SubsetToPage(_squashPage);
        SquashGrid.Page = _squashPage;
        UpdateFastextToolbars();
        UpdateEnhancementList(_squashPage);
        _suppressComboEvents = false;
        UpdateNavigationButtons();
        UpdateUndoToolbar();
        UpdateVideoBookmarkUi();
        CaptureRecentFilePositions();
        LinkNavigationFromSquash(address);
    }

    private void LinkNavigationFromBroadcast((int magazine, int page, int subpage) address)
    {
        if (_linkingPaneNavigation
            || !(_sessionState.LinkPaneNavigation ?? false)
            || !SquashPaneGrid.IsVisible
            || !BroadcastPaneGrid.IsVisible
            || _squashStore.GetInstances(address.magazine, address.page, address.subpage).Count == 0)
            return;

        _linkingPaneNavigation = true;
        try
        {
            SelectSquashAddress(address);
        }
        finally
        {
            _linkingPaneNavigation = false;
        }
    }

    private void LinkNavigationFromSquash((int magazine, int page, int subpage) address)
    {
        if (_linkingPaneNavigation
            || !(_sessionState.LinkPaneNavigation ?? false)
            || !SquashPaneGrid.IsVisible
            || !BroadcastPaneGrid.IsVisible
            || _store.GetInstances(address.magazine, address.page, address.subpage).Count == 0)
            return;

        _linkingPaneNavigation = true;
        try
        {
            SelectBroadcastAddress(address, versionIndex: 0);
        }
        finally
        {
            _linkingPaneNavigation = false;
        }
    }

    private void UpdateEnhancementList(TeletextPage? page)
    {
        EnhancementItemsControl.Items.Clear();
        _enhancementListEntries.Clear();
        _enhancementEntriesByTriplet.Clear();

        if (page is null || page.EnhancementPackets.Count == 0)
        {
            EnhancementInfoText.Text = "X/26 enhancements (0)";
            EnhancementClipboardButton.IsEnabled = false;
            EnhancementCleanupButton.IsEnabled = false;
            AddEnhancementListEntry("No X/26 enhancement packets on this page.");
            return;
        }

        EnhancementClipboardButton.IsEnabled = true;
        EnhancementCleanupButton.IsEnabled = true;

        int displayedTriplets = 0;
        int activeRow = -1;
        int activeColumn = -1;

        foreach (var packet in page.EnhancementPackets.OrderBy(packet => packet.DesignationCode))
        {
            foreach (var triplet in packet.Triplets)
            {
                if (triplet.UncorrectableError)
                {
                    AddEnhancementListEntry(
                        $"d{packet.DesignationCode:X1} t{triplet.TripletNumber:00} · Hamming 24/18 decoding error",
                        packet.DesignationCode,
                        triplet.TripletNumber,
                        packet);
                    displayedTriplets++;
                    continue;
                }

                int extendedMode = triplet.ExtendedMode;
                if (extendedMode == 0x04)
                {
                    activeRow = EnhancementRow(triplet.Address);
                    activeColumn = triplet.Data;
                }
                else if (extendedMode == 0x07 && triplet.Address == 63)
                {
                    activeRow = 0;
                    activeColumn = 8;
                }
                else if (triplet.Address < 40 && extendedMode is >= 0x20 and <= 0x3F)
                {
                    activeColumn = triplet.Address;
                }

                string position = activeRow >= 0 && activeColumn >= 0
                    ? $"r{activeRow:00} c{activeColumn:00}"
                    : triplet.Address < 40
                        ? $"c{triplet.Address:00}"
                        : "global";
                string correction = triplet.CorrectedError ? " · corrected 1-bit error" : string.Empty;
                AddEnhancementListEntry(
                    $"d{packet.DesignationCode:X1} t{triplet.TripletNumber:00} · {position} · " +
                    $"{DescribeEnhancementTriplet(triplet)}{correction}",
                    packet.DesignationCode,
                    triplet.TripletNumber,
                    packet);
                displayedTriplets++;

                // The remaining packet bytes after this marker are padding, not enhancements.
                if (extendedMode == 0x1F && (triplet.Data & 1) != 0)
                    break;
            }
        }

        EnhancementInfoText.Text =
            $"X/26: {page.EnhancementPackets.Count} packet(s), {displayedTriplets} triplet(s)";
    }

    private async void OnCopyEnhancementDiagnosticsClicked(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is null || SquashGrid.Page is not { } page) return;

        var report = new StringBuilder();
        report.AppendLine("TeletextRecoveReese X/26 packet diagnostics");
        report.AppendLine($"Page: {page.Magazine}{page.PageNumber:X2}");
        report.AppendLine($"Subpage: {page.SubPage:X4}");
        report.AppendLine($"Packets: {page.EnhancementPackets.Count}");
        report.AppendLine($"Captured: {DateTimeOffset.Now:O}");
        report.AppendLine();

        foreach (var packet in page.EnhancementPackets.OrderBy(packet => packet.DesignationCode))
        {
            report.AppendLine($"PACKET designation=0x{packet.DesignationCode:X1} sourceIndex={packet.PacketIndex}");
            report.AppendLine($"RAW42: {string.Join(' ', packet.RawPacket.Select(value => $"{value:X2}"))}");
            foreach (var triplet in packet.Triplets.OrderBy(triplet => triplet.TripletNumber))
            {
                string status = triplet.UncorrectableError
                    ? "UNCORRECTABLE"
                    : triplet.CorrectedError ? "CORRECTED" : "OK";
                report.AppendLine(
                    $"  t{triplet.TripletNumber:00}: address=0x{triplet.Address:X2} " +
                    $"mode=0x{triplet.Mode:X2} extended=0x{triplet.ExtendedMode:X2} " +
                    $"data=0x{triplet.Data:X2} hamming={status} | {DescribeEnhancementTriplet(triplet)}");
            }
            report.AppendLine();
        }

        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateText(report.ToString()));
        await Clipboard.SetDataAsync(transfer);

        EnhancementClipboardButton.Content = "✓";
        await Task.Delay(900);
        EnhancementClipboardButton.Content = "📋";
    }

    private void ResetLiveCaptureDateUi()
    {
        _lastLiveCaptureDate = null;
        LiveCaptureDateText.Text = "Last found date packet: --.--.----";
    }

    private void SetLiveCaptureDate(DateOnly date)
    {
        _lastLiveCaptureDate = date;
        LiveCaptureDateText.Text = $"Last found date packet: {FormatConfiguredDate(date)}";
    }

    private void AddEnhancementListEntry(
        string text,
        int designationCode = -1,
        int tripletNumber = -1,
        EnhancementPacket? packet = null)
    {
        var entry = new EnhancementListEntry(text, designationCode, tripletNumber, packet);
        _enhancementListEntries.Add(entry);
        EnhancementItemsControl.Items.Add(entry);
        if (designationCode >= 0 && tripletNumber >= 0)
            _enhancementEntriesByTriplet[(designationCode, tripletNumber)] = entry;
    }

    private void OnEnhancementSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var selectedEntries = (EnhancementItemsControl.SelectedItems?
            .OfType<EnhancementListEntry>() ?? Enumerable.Empty<EnhancementListEntry>())
            .ToHashSet();
        foreach (var entry in _enhancementListEntries)
            entry.IsSelected = entry.Packet is not null && selectedEntries.Contains(entry);
    }

    private void OnDeleteEnhancementPacketClicked(object? sender, RoutedEventArgs e)
    {
        if (_squashPage is null
            || sender is not Button { DataContext: EnhancementListEntry entry }
            || entry.Packet is not { } packet
            || !_squashPage.EnhancementPackets.Contains(packet))
            return;

        EnsurePageHistory(_squashPage);
        if (!PageAssembler.DeleteEnhancementTriplet(
                _squashPage,
                packet,
                entry.TripletNumber))
            return;

        CommitPageEdit(_squashPage);
        UpdateEnhancementList(_squashPage);
        SquashGrid.InvalidateVisual();
    }

    private async void OnRemoveHiddenEnhancementCharactersClicked(object? sender, RoutedEventArgs e)
    {
        if (_squashPage is not { } page) return;
        EnsurePageHistory(page);
        int removed = PageAssembler.RemoveHiddenEnhancementCharacters(page);
        if (removed == 0)
        {
            await ShowMessageAsync("Remove hidden X/26 characters", "Every X/26 character on this page is shown.");
            return;
        }
        CommitPageEdit(page);
        UpdateEnhancementList(page);
        SquashGrid.InvalidateVisual();
    }

    private void OnNativeRemoveAllHiddenEnhancementCharactersClicked(object? sender, EventArgs e) =>
        OnRemoveAllHiddenEnhancementCharactersClicked(sender, new RoutedEventArgs());

    private async void OnRemoveAllHiddenEnhancementCharactersClicked(object? sender, RoutedEventArgs e)
    {
        List<TeletextPage> pages = _squashStore.AllInstances
            .Select(instance => instance.Page)
            .Where(page => page.EnhancementPackets.Count > 0)
            .ToList();
        if (pages.Count == 0)
        {
            await ShowMessageAsync("Remove hidden X/26 characters", "No squashed page has X/26 enhancement packets.");
            return;
        }

        int removed = 0;
        int changedPages = 0;
        foreach (TeletextPage page in pages)
        {
            EnsurePageHistory(page);
            int pageRemoved = PageAssembler.RemoveHiddenEnhancementCharacters(page);
            if (pageRemoved == 0) continue;
            CommitPageEdit(page);
            removed += pageRemoved;
            changedPages++;
        }

        if (_squashPage is not null) UpdateEnhancementList(_squashPage);
        SquashGrid.InvalidateVisual();
        await ShowMessageAsync(
            "Remove hidden X/26 characters",
            removed == 0
                ? "Every X/26 character on the squashed pages is shown."
                : $"Removed {removed:N0} hidden X/26 triplet(s) from {changedPages:N0} page(s). Each page can be restored with Undo.");
    }

    private void OnEnhancementHoverChanged(object? sender, EnhancementHoverChangedEventArgs e)
    {
        foreach (var entry in _enhancementListEntries)
            entry.IsHoverRelated = false;

        if (e.DesignationCode < 0 || e.TripletNumber < 0 || _squashPage is null)
            return;

        (int DesignationCode, int TripletNumber)? activePosition = null;
        foreach (var packet in _squashPage.EnhancementPackets.OrderBy(packet => packet.DesignationCode))
        {
            foreach (var triplet in packet.Triplets)
            {
                if (!triplet.UncorrectableError && triplet.ExtendedMode is 0x04 or 0x07)
                    activePosition = (packet.DesignationCode, triplet.TripletNumber);

                if (packet.DesignationCode == e.DesignationCode
                    && triplet.TripletNumber == e.TripletNumber)
                {
                    if (activePosition is { } position
                        && _enhancementEntriesByTriplet.TryGetValue(position, out var positionEntry))
                        positionEntry.IsHoverRelated = true;

                    if (_enhancementEntriesByTriplet.TryGetValue(
                            (e.DesignationCode, e.TripletNumber),
                            out var characterEntry))
                        characterEntry.IsHoverRelated = true;
                    return;
                }
            }
        }
    }

    private static string DescribeEnhancementTriplet(EnhancementTriplet triplet)
    {
        int mode = triplet.ExtendedMode;
        return mode switch
        {
            0x00 => $"Full-screen colour · data 0x{triplet.Data:X2}",
            0x01 => $"Full-row colour · data 0x{triplet.Data:X2}",
            0x04 => $"Set active position (Level 1.5) · row {EnhancementRow(triplet.Address)}, column {triplet.Data}",
            0x07 => "Address display row 0 (Level 1.5)",
            >= 0x08 and <= 0x0D => $"PDC data · mode 0x{mode:X2}, data 0x{triplet.Data:X2}",
            0x10 => $"Origin modifier · data 0x{triplet.Data:X2}",
            >= 0x11 and <= 0x13 => $"Invoke object · mode 0x{mode:X2}, data 0x{triplet.Data:X2}",
            >= 0x15 and <= 0x17 => $"Define object · mode 0x{mode:X2}, data 0x{triplet.Data:X2}",
            0x18 => $"DRCS mode · data 0x{triplet.Data:X2}",
            0x1F => $"{DescribeTermination(triplet.Data)} (Level 1.5)",
            0x20 => $"Foreground colour · data 0x{triplet.Data:X2}",
            0x21 => $"G1 block-mosaic character · 0x{triplet.Data:X2}",
            0x22 => $"G3 smooth-mosaic character (Level 1.5) · 0x{triplet.Data:X2}",
            0x23 => $"Background colour · data 0x{triplet.Data:X2}",
            0x26 => $"PDC data · 0x{triplet.Data:X2}",
            0x27 => $"Additional flash function · data 0x{triplet.Data:X2}",
            0x28 => $"Modified G0/G2 character set · data 0x{triplet.Data:X2}",
            0x29 => $"G0 character · 0x{triplet.Data:X2}",
            0x2B => $"G3 smooth-mosaic character (Level 2.5) · 0x{triplet.Data:X2}",
            0x2C => $"Display attributes · data 0x{triplet.Data:X2}",
            0x2D => $"DRCS character · 0x{triplet.Data:X2}",
            0x2E => $"Font style (Level 3.5) · data 0x{triplet.Data:X2}",
            0x2F => $"G2 supplementary character (Level 1.5) · 0x{triplet.Data:X2}",
            >= 0x30 and <= 0x3F => DescribeDiacritical(triplet.Data, mode - 0x30),
            _ => $"Reserved mode 0x{mode:X2} · data 0x{triplet.Data:X2}"
        };
    }

    private static string DescribeDiacritical(int characterCode, int diacritical)
    {
        string[] names =
        [
            "no diacritical", "grave", "acute", "circumflex", "tilde", "macron", "breve", "dot above",
            "diaeresis", "dot below", "ring", "cedilla", "underscore", "double acute", "ogonek", "caron"
        ];
        string[] combiningMarks =
        [
            "", "\u0300", "\u0301", "\u0302", "\u0303", "\u0304", "\u0306", "\u0307",
            "\u0308", "\u0323", "\u030A", "\u0327", "\u0332", "\u030B", "\u0328", "\u030C"
        ];

        string source = characterCode is >= 0x20 and <= 0x7E
            ? ((char)characterCode).ToString()
            : $"0x{characterCode:X2}";
        string result = characterCode is >= 0x20 and <= 0x7E
            ? (source + combiningMarks[diacritical]).Normalize()
            : source;
        return $"G0 character {names[diacritical]} (Level 1.5) · {source} → {result}";
    }

    private static int EnhancementRow(int address) => address == 40 ? 24 : address - 40;

    private static string DescribeTermination(int data) => (data & 0x07) switch
    {
        0 => "End object; more objects follow",
        1 => "End last object; intermediate object data follow",
        2 => "End object on last page; more objects follow",
        3 => "End last object on last page",
        4 => "End local object; more local objects follow",
        5 => "End last local object",
        6 => "End enhancement data; local objects follow",
        _ => "End enhancement data; no local objects follow"
    };

    private async void OnJumpToBroadcastClicked(object? sender, RoutedEventArgs e)
    {
        if (!TryGetSquashAddress(out var address)) return;
        if (_store.GetInstances(address.magazine, address.page, address.subpage).Count == 0)
        {
            await ShowPageNotFoundAsync(address, "full broadcast");
            return;
        }
        SelectBroadcastAddress(address, versionIndex: 0);
    }

    private async void OnJumpToSquashClicked(object? sender, RoutedEventArgs e)
    {
        if (!TryGetBroadcastAddress(out var address)) return;
        if (_squashStore.GetInstances(address.magazine, address.page, address.subpage).Count == 0)
        {
            int versionIndex = VersionComboBox.SelectedIndex;
            bool copyPage = await ShowPageNotFoundAsync(
                address,
                "squashed capture",
                offerCopyPage: true);
            if (copyPage)
                CopyBroadcastPageToSquash(address, versionIndex);
            return;
        }
        SelectSquashAddress(address);
    }

    private async Task<bool> ShowPageNotFoundAsync(
        (int magazine, int page, int subpage) address,
        string target,
        bool offerCopyPage = false)
    {
        bool copyPage = false;
        var closeButton = new Button
        {
            Content = "OK",
            Width = 80,
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        Button? copyButton = null;
        if (offerCopyPage)
        {
            copyButton = new Button
            {
                Content = "Copy page",
                Width = 100,
            };
            buttons.Children.Add(copyButton);
        }
        buttons.Children.Add(closeButton);
        var dialog = new Window
        {
            Title = "Page not found",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Page {address.magazine}{address.page:X2}, subpage {address.subpage:X4}, does not exist in the loaded {target}.",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    buttons,
                }
            }
        };
        if (copyButton is not null)
        {
            copyButton.Click += (_, _) =>
            {
                copyPage = true;
                dialog.Close();
            };
        }
        closeButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        return copyPage;
    }

    private async void OnCopyToSquashClicked(object? sender, RoutedEventArgs e)
    {
        if (!TryGetBroadcastAddress(out var source) || BroadcastGrid.Page is not { } sourcePage) return;
        int versionIndex = _store.GetInstances(source.magazine, source.page, source.subpage)
            .ToList().FindIndex(instance => ReferenceEquals(instance.Page, sourcePage));
        if (versionIndex < 0) return;
        var target = await ShowNewPageDialogAsync(source);
        if (target is not { } address) return;
        if (_squashStore.GetInstances(address.magazine, address.page, address.subpage).Count > 0
            && !await ConfirmDeletePageAsync(address, overwrite: true)) return;
        CopyBroadcastPageToSquash(source, versionIndex, address);
    }

    private void CopyBroadcastPageToSquash(
        (int magazine, int page, int subpage) address,
        int versionIndex,
        (int magazine, int page, int subpage)? destination = null)
    {
        var instances = _store.GetInstances(address.magazine, address.page, address.subpage);
        if (versionIndex < 0 || versionIndex >= instances.Count) return;

        TeletextPage sourcePage = GetBroadcastPage(instances[versionIndex]);
        EnsureBroadcastFastextLoaded(sourcePage);
        EnsureBroadcastEnhancementsLoaded(sourcePage);

        address = destination ?? address;
        byte[] CopyPacket(byte[] packet)
        {
            var copy = (byte[])packet.Clone();
            int first = Hamming.Decode84(copy[0]).Value;
            copy[0] = Hamming.Encode84((first & 8) | (address.magazine & 7));
            return copy;
        }

        var copiedPage = new TeletextPage
        {
            Magazine = address.magazine,
            PageNumber = address.page,
            SubPage = address.subpage,
        };
        for (int row = 0; row < copiedPage.RawRows.Length; row++)
        {
            if (sourcePage.RawRows[row] is { } raw)
            {
                var packet = CopyPacket(raw);
                if (row == 0)
                {
                    packet[2] = Hamming.Encode84(address.page & 15);
                    packet[3] = Hamming.Encode84(address.page >> 4);
                    PageStore.RewriteSubpageHeader(packet, address.subpage);
                }
                PageAssembler.ApplyRow(copiedPage, row, packet);
            }
        }

        foreach (var packet in sourcePage.EffectiveCharacterSetPackets)
            PageAssembler.ApplyCharacterSetPacket(copiedPage, CopyPacket(packet.RawPacket));

        PageAssembler.ReplaceEnhancementPackets(
            copiedPage,
            sourcePage.EnhancementPackets.Select(packet =>
                (CopyPacket(packet.RawPacket), -1)));
        if (sourcePage.FastextPacket is { } fastext)
        {
            var packet = CopyPacket(fastext);
            // Fastext magazine addresses are relative to the containing page.
            int magazineDelta = (sourcePage.Magazine & 7) ^ (address.magazine & 7);
            for (int link = 0; link < 6 && magazineDelta != 0; link++)
            {
                int offset = 3 + link * 6;
                packet[offset + 3] = Hamming.Encode84(Hamming.Decode84(packet[offset + 3]).Value ^ ((magazineDelta & 1) << 3));
                packet[offset + 5] = Hamming.Encode84(Hamming.Decode84(packet[offset + 5]).Value ^ ((magazineDelta & 6) << 1));
            }
            PageAssembler.ApplyFastextPacket(copiedPage, packet);
        }

        if (destination is not null)
            foreach (var removed in _squashStore.RemoveAddress(address.magazine, address.page, address.subpage))
            {
                MarkSourcePacketsDeleted(removed.Page);
                _pageHistories.Remove(removed.Page);
            }

        _squashStore.AddInstance(new PageInstance
        {
            Magazine = address.magazine,
            PageNumber = address.page,
            Subpage = address.subpage,
            Page = copiedPage,
        });
        EnsurePageHistory(copiedPage);

        _lastAddedCombinedPage = (address.magazine << 8) | address.page;
        _lastAddedSubpage = address.subpage;
        _squashPaneEstablished = true;
        _structuralDirty = true;
        ShowSquashEditor();
        PopulateSquashPageCombo();
        SelectSquashAddress(address);
        UpdateSquashFileFooter();
        UpdateDirtyFromHistories();
    }

    private bool TryGetBroadcastAddress(out (int magazine, int page, int subpage) address)
    {
        address = default;
        if (!TryGetSelectedMagazine(out var magazine)
            || !TryGetSelectedPageNumber(out var page)
            || !TryGetSelectedSubpage(out var subpage)) return false;
        address = (magazine, page, subpage);
        return true;
    }

    private bool TryGetSquashAddress(out (int magazine, int page, int subpage) address)
    {
        address = default;
        if (!TryGetSelectedSquashMagazine(out var magazine)
            || !TryGetSelectedSquashPageNumber(out var page)
            || !TryGetSelectedSquashSubpage(out var subpage)) return false;
        address = (magazine, page, subpage);
        return true;
    }

    private void UpdateNavigationButtons()
    {
        var broadcastAddresses = _store.GetKnownAddresses().ToList();
        int broadcastIndex = TryGetBroadcastAddress(out var broadcastAddress)
            ? broadcastAddresses.FindIndex(address => address == broadcastAddress)
            : -1;
        BroadcastHeaderAddressText.Text = broadcastIndex >= 0
            ? $"P: {broadcastAddress.magazine}{broadcastAddress.page:X2}, S:{broadcastAddress.subpage:X4}"
            : string.Empty;
        BroadcastPreviousButton.IsEnabled = broadcastIndex > 0;
        BroadcastNextButton.IsEnabled = broadcastIndex >= 0 && broadcastIndex < broadcastAddresses.Count - 1;
        BroadcastHeaderPreviousButton.IsEnabled = BroadcastPreviousButton.IsEnabled;
        BroadcastHeaderNextButton.IsEnabled = BroadcastNextButton.IsEnabled;

        var squashAddresses = _squashStore.GetKnownAddresses().ToList();
        int squashIndex = TryGetSquashAddress(out var squashAddress)
            ? squashAddresses.FindIndex(address => address == squashAddress)
            : -1;
        SquashHeaderAddressText.Text = squashIndex >= 0
            ? $"P: {squashAddress.magazine}{squashAddress.page:X2}, S:{squashAddress.subpage:X4}"
            : string.Empty;
        SquashPreviousButton.IsEnabled = squashIndex > 0;
        SquashNextButton.IsEnabled = squashIndex >= 0 && squashIndex < squashAddresses.Count - 1;
        SquashHeaderPreviousButton.IsEnabled = SquashPreviousButton.IsEnabled;
        SquashHeaderNextButton.IsEnabled = SquashNextButton.IsEnabled;
        UpdateNavigationMenuAvailability();
        SquashDeletePageButton.IsEnabled = squashIndex >= 0;
        bool canSwapSubpages = _squashFileOpen && squashIndex >= 0
            && _squashStore.GetKnownSubpages(squashAddress.magazine, squashAddress.page).Take(2).Count() == 2;
        SwapSubpagesMenuItem.IsEnabled = canSwapSubpages;
        if (_nativeSwapSubpagesMenuItem is not null)
            _nativeSwapSubpagesMenuItem.IsEnabled = canSwapSubpages;
        UpdateRestorationProgress(squashAddresses.Count, squashIndex);

        SquashJumpToBroadcastButton.IsEnabled = _broadcastFileOpen;
        BroadcastJumpToSquashButton.IsEnabled = _squashFileOpen;
        BroadcastServiceDataMenuItem.IsEnabled = _broadcastFileOpen;
        if (_nativeBroadcastServiceDataMenuItem is not null)
            _nativeBroadcastServiceDataMenuItem.IsEnabled = _broadcastFileOpen;
        bool canSelectBroadcastRange = _broadcastFileOpen && _store.TotalInstanceCount > 0;
        SelectBroadcastSampleRangeMenuItem.IsEnabled = canSelectBroadcastRange;
        if (_nativeSelectBroadcastSampleRangeMenuItem is not null)
            _nativeSelectBroadcastSampleRangeMenuItem.IsEnabled = canSelectBroadcastRange;
        UpdateCreateSquashedStreamMenuAvailability();
        UpdateSquashAddressToolbarVisibility();
    }

    private void UpdateNavigationMenuAvailability()
    {
        bool canManageSquashedPages = CanManageSquashedPages();
        ManageSquashedPagesMenuItem.IsEnabled = canManageSquashedPages;
        if (_nativeManageSquashedPagesMenuItem is not null)
            _nativeManageSquashedPagesMenuItem.IsEnabled = canManageSquashedPages;
        bool broadcastActive = IsActiveGrid() == BroadcastGrid;
        bool canNavigatePrevious = broadcastActive
            ? BroadcastPreviousButton.IsEnabled
            : SquashPreviousButton.IsEnabled;
        bool canNavigateNext = broadcastActive
            ? BroadcastNextButton.IsEnabled
            : SquashNextButton.IsEnabled;

        PreviousPageMenuItem.IsEnabled = canNavigatePrevious;
        NextPageMenuItem.IsEnabled = canNavigateNext;
        if (_nativePreviousPageMenuItem is not null)
            _nativePreviousPageMenuItem.IsEnabled = canNavigatePrevious;
        if (_nativeNextPageMenuItem is not null)
            _nativeNextPageMenuItem.IsEnabled = canNavigateNext;
    }

    private void UpdateCreateSquashedStreamMenuAvailability()
    {
        bool canCreate = _broadcastFileOpen
            && _broadcastPackets.Count > 0
            && !_squashPaneEstablished;
        CreateSquashedStreamMenuItem.IsEnabled = canCreate;
        if (_nativeCreateSquashedStreamMenuItem is not null)
            _nativeCreateSquashedStreamMenuItem.IsEnabled = canCreate;

        bool canApplyRepairs = SquashPaneGrid.IsVisible
            && _broadcastFileOpen
            && _broadcastPackets.Count > 0
            && _squashFileOpen
            && _squashStore.TotalInstanceCount > 0;
        ApplySquashedRepairsMenuItem.IsVisible = true;
        ApplySquashedRepairsMenuItem.IsEnabled = canApplyRepairs;
        if (_nativeApplySquashedRepairsMenuItem is not null)
        {
            _nativeApplySquashedRepairsMenuItem.IsVisible = true;
            _nativeApplySquashedRepairsMenuItem.IsEnabled = canApplyRepairs;
        }
    }

    private void UpdateRestorationProgress(int totalAddresses, int currentIndex)
    {
        int completed = currentIndex >= 0 ? currentIndex + 1 : 0;
        SquashRestorationProgressBar.Maximum = Math.Max(totalAddresses, 1);
        SquashRestorationProgressBar.Value = Math.Clamp(completed, 0, totalAddresses);

        int percentage = totalAddresses > 0
            ? (int)Math.Round(completed * 100.0 / totalAddresses)
            : 0;
        SquashRestorationProgressText.Text =
            $"{completed} / {totalAddresses}  ({percentage}%)";
    }

    private void UpdateSquashAddressToolbarVisibility()
    {
        bool hasMultipleSquashAddresses = _squashStore.GetKnownAddresses().Take(2).Count() > 1;
        SquashToolbar.IsVisible = hasMultipleSquashAddresses;
    }

    private void UpdateWorkspacePaneVisibility()
    {
        bool broadcastVisible = BroadcastPaneGrid.IsVisible;
        bool broadcastOnly = broadcastVisible && !_squashPaneEstablished;
        bool transferVisible = broadcastVisible && _squashPaneEstablished;
        bool squashVisible = !broadcastOnly;

        SquashPaneGrid.IsVisible = squashVisible;
        TransferPaneGrid.IsVisible = transferVisible;
        UpdateSquashOnlyFileActionsVisibility(squashVisible);
        UpdateWindowAndPaneTitles();
        ApplyX26EnhancementsSidebarVisibility(resizeWindow: false);
        ApplyVideoBookmarkSidebarVisibility(resizeWindow: false);
        UpdateCreateSquashedStreamMenuAvailability();
        FitWindowToContent();

        if (broadcastOnly)
        {
            SquashGrid.IsActive = false;
            SquashGrid.ClearSelection();
            BroadcastGrid.IsActive = true;
        }
    }

    private void HideUntitledUnmodifiedSquashForBroadcast()
    {
        if (_squashFileOpen
            && string.IsNullOrWhiteSpace(_squashFilePath)
            && !_squashDirty)
            _squashPaneEstablished = false;
    }

    private void UpdateSquashOnlyFileActionsVisibility(bool squashVisible)
    {
        SaveMenuItem.IsEnabled = squashVisible;
        SaveAsMenuItem.IsEnabled = squashVisible;
        BatchExportScreenshotsMenuItem.IsEnabled = squashVisible;
        ExportVideoMenuItem.IsEnabled = squashVisible;
        if (_nativeSaveMenuItem is not null)
            _nativeSaveMenuItem.IsEnabled = squashVisible;
        if (_nativeSaveAsMenuItem is not null)
            _nativeSaveAsMenuItem.IsEnabled = squashVisible;
        if (_nativeBatchExportScreenshotsMenuItem is not null)
            _nativeBatchExportScreenshotsMenuItem.IsEnabled = squashVisible;
        if (_nativeExportVideoMenuItem is not null)
            _nativeExportVideoMenuItem.IsEnabled = squashVisible;
    }

    // ---- Full broadcast stream: Magazine -> Page -> Subpage -> Version cascade --

    private void PopulatePageCombo()
    {
        _suppressComboEvents = true;

        MagazineComboBox.Items.Clear();
        foreach (var magazine in _store.GetKnownMagazines())
            MagazineComboBox.Items.Add(magazine.ToString());

        _suppressComboEvents = false;

        if (MagazineComboBox.Items.Count > 0)
            MagazineComboBox.SelectedIndex = 0; // triggers OnMagazineComboChanged, cascades down
        else
            UpdateNavigationButtons();
    }

    private void PopulateSquashPageCombo()
    {
        _suppressComboEvents = true;

        SquashMagazineComboBox.Items.Clear();
        foreach (var magazine in _squashStore.GetKnownMagazines())
            SquashMagazineComboBox.Items.Add(magazine.ToString());

        _suppressComboEvents = false;

        if (SquashMagazineComboBox.Items.Count > 0)
            SquashMagazineComboBox.SelectedIndex = 0; // cascades to OnSquashMagazineComboChanged
        else
            UpdateNavigationButtons();
    }

    private void OnMagazineComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        StopFlashRoll();
        if (!TryGetSelectedMagazine(out var magazine)) return;

        _suppressComboEvents = true;
        PageNumberComboBox.Items.Clear();
        foreach (var page in _store.GetKnownPageNumbers(magazine))
            PageNumberComboBox.Items.Add(FormatPageNumberLabel(page));
        _suppressComboEvents = false;

        if (PageNumberComboBox.Items.Count > 0)
            PageNumberComboBox.SelectedIndex = 0; // cascades to OnPageNumberComboChanged
    }

    private void OnPageNumberComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        StopFlashRoll();
        if (!TryGetSelectedMagazine(out var magazine)) return;
        if (!TryGetSelectedPageNumber(out var page)) return;

        _suppressComboEvents = true;
        SubpageComboBox.Items.Clear();
        foreach (var subpage in _store.GetKnownSubpages(magazine, page))
            SubpageComboBox.Items.Add(FormatSubpageLabel(subpage));
        _suppressComboEvents = false;

        if (SubpageComboBox.Items.Count > 0)
            SubpageComboBox.SelectedIndex = 0; // cascades to OnSubpageComboChanged
    }

    private void OnSubpageComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        StopFlashRoll();
        if (!TryGetSelectedMagazine(out var magazine)) return;
        if (!TryGetSelectedPageNumber(out var page)) return;
        if (!TryGetSelectedSubpage(out var subpage)) return;

        var instances = _store.GetInstances(magazine, page, subpage);

        _suppressComboEvents = true;
        VersionComboBox.Items.Clear();
        for (int i = 0; i < instances.Count; i++)
            VersionComboBox.Items.Add($"v{i}");
        _suppressComboEvents = false;

        if (VersionComboBox.Items.Count > 0)
            VersionComboBox.SelectedIndex = 0; // cascades to OnVersionComboChanged
        else
            UpdateBroadcastVersionButtons();
    }

    private void OnVersionComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        StopFlashRoll();
        if (!TryGetSelectedMagazine(out var magazine)) return;
        if (!TryGetSelectedPageNumber(out var page)) return;
        if (!TryGetSelectedSubpage(out var subpage)) return;
        if (VersionComboBox.SelectedIndex < 0) return;

        var instances = _store.GetInstances(magazine, page, subpage);
        if (VersionComboBox.SelectedIndex >= instances.Count) return;

        var selectedPage = GetBroadcastPage(instances[VersionComboBox.SelectedIndex]);
        PrepareBroadcastPageForDisplay(selectedPage);
        BroadcastGrid.Page = selectedPage;
        UpdateFastextToolbars();
        UpdateBroadcastVersionButtons();
        UpdateNavigationButtons();
        UpdateVideoBookmarkUi();
        CaptureRecentFilePositions();
        LinkNavigationFromBroadcast((magazine, page, subpage));
    }

    private void OnBroadcastVersionToolbarSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateBroadcastVersionButtons();

    private void OnBroadcastVersionToolbarPointerExited(object? sender, PointerEventArgs e)
    {
        RestoreSelectedBroadcastVersionAfterPreview();
        Dispatcher.UIThread.Post(UpdateBroadcastVersionButtons, DispatcherPriority.Background);
    }

    private void UpdateBroadcastVersionButtons()
    {
        CopyToSquashButton.IsEnabled = BroadcastGrid.Page is not null;
        if (BroadcastVersionButtonsGrid is null) return;

        // Keep the current button range stable while it is being used. Rebuilding
        // immediately after a click moves a different version under the stationary
        // pointer and causes an unintended hover preview. The toolbar's PointerExited
        // handler refreshes and recentres the range around the new selection.
        if (BroadcastEditToolbar.IsPointerOver)
        {
            UpdateBroadcastVersionButtonSelectionStyles();
            return;
        }

        BroadcastVersionButtonsGrid.Children.Clear();

        int total = VersionComboBox.Items.Count;
        BroadcastFlashRollButton.IsEnabled = total > 1;
        int selected = VersionComboBox.SelectedIndex;
        if (total <= 0 || selected < 0)
        {
            BroadcastFastPreviewText.IsVisible = false;
            return;
        }

        double availableWidth = BroadcastEditToolbar.Bounds.Width - 12;
        const double buttonSlotWidth = 60;
        const double fastPreviewWidth = 105;
        bool showFastPreview = availableWidth > 0
            && total * buttonSlotWidth + fastPreviewWidth <= availableWidth;
        BroadcastFastPreviewText.IsVisible = showFastPreview;
        double buttonsAvailableWidth = showFastPreview
            ? availableWidth - fastPreviewWidth
            : availableWidth;
        int visibleCount = availableWidth > 0
            ? Math.Clamp((int)(buttonsAvailableWidth / buttonSlotWidth), 1, total)
            : Math.Min(total, 8);
        int first = Math.Clamp(selected - visibleCount / 2, 0, total - visibleCount);

        for (int versionIndex = first; versionIndex < first + visibleCount; versionIndex++)
        {
            int capturedIndex = versionIndex;
            var button = new Button
            {
                Tag = versionIndex,
                Content = $"v{versionIndex}",
                Width = 58,
                Height = 28,
                Margin = new Thickness(1, 0),
                Padding = new Thickness(4, 0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                FontSize = 12,
                FontWeight = versionIndex == selected ? FontWeight.Bold : FontWeight.Normal,
                Background = versionIndex == selected
                    ? new SolidColorBrush(Color.Parse("#506FAF"))
                    : new SolidColorBrush(Color.Parse("#3A3A3D")),
                BorderBrush = versionIndex == selected
                    ? new SolidColorBrush(Color.Parse("#A8C8FF"))
                    : new SolidColorBrush(Color.Parse("#55555A")),
            };
            button.Click += (_, _) => VersionComboBox.SelectedIndex = capturedIndex;
            button.PointerEntered += (_, _) => PreviewBroadcastVersion(capturedIndex);
            button.PointerExited += (_, _) => RestoreSelectedBroadcastVersionAfterPreview();
            BroadcastVersionButtonsGrid.Children.Add(button);
        }
    }

    private void UpdateBroadcastVersionButtonSelectionStyles()
    {
        int selected = VersionComboBox.SelectedIndex;
        foreach (Button button in BroadcastVersionButtonsGrid.Children.OfType<Button>())
        {
            bool isSelected = button.Tag is int versionIndex && versionIndex == selected;
            button.FontWeight = isSelected ? FontWeight.Bold : FontWeight.Normal;
            button.Background = new SolidColorBrush(Color.Parse(
                isSelected ? "#506FAF" : "#3A3A3D"));
            button.BorderBrush = new SolidColorBrush(Color.Parse(
                isSelected ? "#A8C8FF" : "#55555A"));
        }
    }

    private void PreviewBroadcastVersion(int versionIndex)
    {
        if (_flashRollActive) return;
        if (!TryGetSelectedMagazine(out int magazine)
            || !TryGetSelectedPageNumber(out int page)
            || !TryGetSelectedSubpage(out int subpage))
            return;

        var instances = _store.GetInstances(magazine, page, subpage);
        if (versionIndex < 0 || versionIndex >= instances.Count) return;
        var previewPage = GetBroadcastPage(instances[versionIndex]);
        PrepareBroadcastPageForDisplay(previewPage);
        _previewingBroadcastVersion = true;
        BroadcastGrid.Page = previewPage;
        UpdateFastextToolbars();
    }

    private void RestoreSelectedBroadcastVersionAfterPreview()
    {
        if (_flashRollActive) return;
        if (!_previewingBroadcastVersion
            || !TryGetSelectedMagazine(out int magazine)
            || !TryGetSelectedPageNumber(out int page)
            || !TryGetSelectedSubpage(out int subpage))
            return;

        _previewingBroadcastVersion = false;
        var instances = _store.GetInstances(magazine, page, subpage);
        int selected = VersionComboBox.SelectedIndex;
        if (selected < 0 || selected >= instances.Count) return;
        var selectedPage = GetBroadcastPage(instances[selected]);
        PrepareBroadcastPageForDisplay(selectedPage);
        BroadcastGrid.Page = selectedPage;
        UpdateFastextToolbars();
    }

    private void OnBroadcastFlashRollClicked(object? sender, RoutedEventArgs e)
    {
        if (_flashRollActive)
        {
            StopFlashRoll();
            return;
        }

        if (!TryGetBroadcastAddress(out var address)) return;
        var instances = _store.GetInstances(address.magazine, address.page, address.subpage);
        int selected = VersionComboBox.SelectedIndex;
        if (instances.Count < 2 || selected < 0 || selected >= instances.Count) return;

        RestoreSelectedBroadcastVersionAfterPreview();
        _flashRollAddress = address;
        _flashRollStartVersion = selected;
        _flashRollOffset = 0;
        _flashRollActive = true;
        _previewingBroadcastVersion = true;
        UpdateFlashRollButton();
        _flashRollTimer.Start();
    }

    private void OnFlashRollTick(object? sender, EventArgs e)
    {
        if (!_flashRollActive
            || _flashRollAddress is not { } address
            || !TryGetBroadcastAddress(out var currentAddress)
            || currentAddress != address)
        {
            StopFlashRoll();
            return;
        }

        var instances = _store.GetInstances(address.magazine, address.page, address.subpage);
        if (instances.Count < 2 || _flashRollStartVersion >= instances.Count)
        {
            StopFlashRoll();
            return;
        }

        _flashRollOffset = (_flashRollOffset + 1) % instances.Count;
        int versionIndex = (_flashRollStartVersion + _flashRollOffset) % instances.Count;
        var page = GetBroadcastPage(instances[versionIndex]);
        PrepareBroadcastPageForDisplay(page);
        BroadcastGrid.Page = page;
        UpdateFastextToolbars();
    }

    private void StopFlashRoll()
    {
        if (!_flashRollActive)
        {
            _flashRollTimer?.Stop();
            UpdateFlashRollButton();
            return;
        }

        _flashRollTimer.Stop();
        _flashRollActive = false;
        _flashRollAddress = null;
        _flashRollOffset = 0;
        _previewingBroadcastVersion = false;

        if (TryGetBroadcastAddress(out var address))
        {
            var instances = _store.GetInstances(address.magazine, address.page, address.subpage);
            int selected = VersionComboBox.SelectedIndex;
            if (selected >= 0 && selected < instances.Count)
            {
                var selectedPage = GetBroadcastPage(instances[selected]);
                PrepareBroadcastPageForDisplay(selectedPage);
                BroadcastGrid.Page = selectedPage;
                UpdateFastextToolbars();
            }
        }

        UpdateFlashRollButton();
    }

    private void UpdateFlashRollButton()
    {
        if (BroadcastFlashRollButton is null) return;
        BroadcastFlashRollButton.Content = _flashRollActive ? "Roll: on" : "Roll: off";
        BroadcastFlashRollButton.Background = _flashRollActive
            ? new SolidColorBrush(Color.Parse("#8A5B20"))
            : null;
    }

    private void PrepareBroadcastPageForDisplay(TeletextPage page)
    {
        ApplyFileG0SubsetToPage(page);
        EnsureBroadcastFastextLoaded(page);
        if (BroadcastGrid.ShowDiacriticMarkers)
            EnsureBroadcastEnhancementsLoaded(page);
    }

    private void EnsureBroadcastFastextLoaded(TeletextPage page)
    {
        if (!_broadcastFastextScanned.Add(page)) return;

        int headerPacketIndex = page.RawRowPacketIndices[0];
        if (headerPacketIndex < 0 || headerPacketIndex >= _broadcastPackets.Count) return;
        for (int packetIndex = headerPacketIndex + 1; packetIndex < _broadcastPackets.Count; packetIndex++)
        {
            byte[] rawPacket = _broadcastPackets[packetIndex];
            var low = Hamming.Decode84(rawPacket[0]);
            var high = Hamming.Decode84(rawPacket[1]);
            if (low.UncorrectableError || high.UncorrectableError) continue;
            int address = low.Value | (high.Value << 4);
            int row = (address >> 3) & 0x1F;
            int magazineBits = address & 0x07;
            int magazine = magazineBits == 0 ? 8 : magazineBits;
            if (magazine != page.Magazine) continue;
            if (row == 0) break;
            if (row == 27 && PageAssembler.ApplyFastextPacket(page, rawPacket, packetIndex))
                break;
        }
    }

    private void EnsureBroadcastEnhancementsLoaded(TeletextPage page)
    {
        if (!_broadcastEnhancementsScanned.Add(page)) return;

        int headerPacketIndex = page.RawRowPacketIndices[0];
        if (headerPacketIndex < 0 || headerPacketIndex >= _broadcastPackets.Count) return;

        for (int packetIndex = headerPacketIndex + 1; packetIndex < _broadcastPackets.Count; packetIndex++)
        {
            byte[] rawPacket = _broadcastPackets[packetIndex];
            var low = Hamming.Decode84(rawPacket[0]);
            var high = Hamming.Decode84(rawPacket[1]);
            if (low.UncorrectableError || high.UncorrectableError) continue;

            int mrag = low.Value | (high.Value << 4);
            int row = (mrag >> 3) & 0x1F;
            int magazineBits = mrag & 0x07;
            int magazine = magazineBits == 0 ? 8 : magazineBits;
            if (magazine != page.Magazine) continue;
            if (row == 0) break;
            if (row != 26) continue;

            var enhancement = PageAssembler.DecodeEnhancementPacket(rawPacket, packetIndex);
            if (enhancement is not null)
                page.EnhancementPackets.Add(enhancement);
        }

        if (page.EnhancementPackets.Count > 0)
            PageAssembler.ApplyLevel15Enhancements(page);
    }

    private bool TryGetSelectedMagazine(out int magazine)
    {
        magazine = 0;
        return MagazineComboBox.SelectedItem is string s && int.TryParse(s, out magazine);
    }

    private bool TryGetSelectedPageNumber(out int page)
    {
        page = 0;
        return PageNumberComboBox.SelectedItem is string s
            && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out page);
    }

    private bool TryGetSelectedSubpage(out int subpage)
    {
        subpage = 0;
        return SubpageComboBox.SelectedItem is string s && TryParseSubpageLabel(s, out subpage);
    }

    // ---- Recovered squash: not wired to a store yet - "Open squashed..." and the
    // actual squash-building workflow (transfer buttons in the middle column) come
    // later. These handlers exist now purely so the XAML's SelectionChanged bindings
    // compile; they intentionally do nothing yet.

    private void OnSquashMagazineComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        if (!TryGetSelectedSquashMagazine(out var magazine)) return;

        _suppressComboEvents = true;
        SquashPageNumberComboBox.Items.Clear();
        foreach (var page in _squashStore.GetKnownPageNumbers(magazine))
            SquashPageNumberComboBox.Items.Add(FormatPageNumberLabel(page));
        _suppressComboEvents = false;

        if (SquashPageNumberComboBox.Items.Count > 0)
            SquashPageNumberComboBox.SelectedIndex = 0; // cascades to OnSquashPageNumberComboChanged
    }

    private void OnSquashPageNumberComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        if (!TryGetSelectedSquashMagazine(out var magazine)) return;
        if (!TryGetSelectedSquashPageNumber(out var page)) return;

        _suppressComboEvents = true;
        SquashSubpageComboBox.Items.Clear();
        foreach (var subpage in _squashStore.GetKnownSubpages(magazine, page))
            SquashSubpageComboBox.Items.Add(FormatSubpageLabel(subpage));
        _suppressComboEvents = false;

        if (SquashSubpageComboBox.Items.Count > 0)
            SquashSubpageComboBox.SelectedIndex = 0; // cascades to OnSquashSubpageComboChanged
    }

    private void OnSquashSubpageComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents) return;
        if (!TryGetSelectedSquashMagazine(out var magazine)) return;
        if (!TryGetSelectedSquashPageNumber(out var page)) return;
        if (!TryGetSelectedSquashSubpage(out var subpage)) return;

        var instances = _squashStore.GetInstances(magazine, page, subpage);
        if (instances.Count > 0)
        {
            _suppressComboEvents = true;
            // No version combo for squash - just use the first instance
            _squashPage = instances[0].Page;
            ApplyFileG0SubsetToPage(_squashPage);
            SquashGrid.Page = _squashPage;
            UpdateFastextToolbars();
            UpdateEnhancementList(_squashPage);
            _suppressComboEvents = false;
        }
        UpdateNavigationButtons();
        UpdateUndoToolbar();
        UpdateVideoBookmarkUi();
        CaptureRecentFilePositions();
        LinkNavigationFromSquash((magazine, page, subpage));
    }

    private bool TryGetSelectedSquashMagazine(out int magazine)
    {
        magazine = 0;
        return SquashMagazineComboBox.SelectedItem is string s && int.TryParse(s, out magazine);
    }

    private bool TryGetSelectedSquashPageNumber(out int page)
    {
        page = 0;
        return SquashPageNumberComboBox.SelectedItem is string s
            && int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out page);
    }

    private bool TryGetSelectedSquashSubpage(out int subpage)
    {
        subpage = 0;
        return SquashSubpageComboBox.SelectedItem is string s && TryParseSubpageLabel(s, out subpage);
    }

    private void OnSquashVersionComboChanged(object? sender, SelectionChangedEventArgs e) { }

    // ---- Label formatting (kept in one place so parsing always matches formatting) --

    private static string FormatPageNumberLabel(int page) => $"{page:X2}";

    private static string FormatSubpageLabel(int subpage) => $"{subpage:X4}";

    private static bool TryParseSubpageLabel(string label, out int subpage) =>
        int.TryParse(label, System.Globalization.NumberStyles.HexNumber, null, out subpage);

    // ---- Menu handlers -------------------------------------------------------------

    private async Task<RecoverySquashOptions?> ShowRecoverySquashOptionsAsync()
    {
        var minimumRows = new NumericUpDown
        {
            Minimum = 0, Maximum = 24, Value = 3, Width = 150,
        };
        var limitSubpages = new CheckBox
        {
            Content = "Discard subpages above",
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var maximumSubpage = new NumericUpDown
        {
            Minimum = 0, Maximum = 0x1FFF, Value = 99, Width = 150,
        };
        var standardPages = new CheckBox
        {
            Content = "Standard decimal page numbers only (100–899)",
            IsChecked = true,
        };
        var minimumReceptions = new NumericUpDown
        {
            Minimum = 1, Maximum = 1000, Value = 1, Width = 150,
        };
        var keepInfrequentlyReceivedRows = new CheckBox
        {
            Content = "Keep infrequently received rows",
            IsChecked = false,
        };
        var separateContentVariants = new CheckBox
        {
            Content = "Detect rotating pages with the same address",
            IsChecked = false,
        };
        ToolTip.SetTip(separateContentVariants,
            "Recover repeatedly observed contents as separate virtual subpages.");
        var requireServiceHeader = new CheckBox
        {
            Content = "Require service-name header match",
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var headerSimilarity = new NumericUpDown
        {
            Minimum = 0, Maximum = 100, Value = 60, Width = 150,
        };
        ToolTip.SetTip(keepInfrequentlyReceivedRows,
            "Keep text rows even when absent from most copies. May retain stray content on empty lines.");
        ToolTip.SetTip(requireServiceHeader,
            "Match stable service-name characters learned from the stream; ignore clocks and page numbers.");
        var createButton = new Button
        {
            Content = "Create",
            Width = 90,
            IsDefault = true,
        };
        var cancelButton = new Button
        {
            Content = "Cancel",
            Width = 90,
            IsCancel = true,
        };
        var dialog = new Window
        {
            Title = "Create squashed stream",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer
            {
                MaxHeight = 680,
                Content = new StackPanel
                {
                    Width = 590,
                    Margin = new Thickness(20),
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "Recovery filters",
                            FontWeight = FontWeight.SemiBold,
                            FontSize = 16,
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children =
                            {
                                new TextBlock { Text = "Minimum distinct body rows", Width = 300, VerticalAlignment = VerticalAlignment.Center },
                                minimumRows,
                            },
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children = { limitSubpages, maximumSubpage, new TextBlock { Text = "(decimal)", VerticalAlignment = VerticalAlignment.Center } },
                        },
                        standardPages,
                        keepInfrequentlyReceivedRows,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children =
                            {
                                new TextBlock { Text = "Minimum receptions of an address", Width = 300, VerticalAlignment = VerticalAlignment.Center },
                                minimumReceptions,
                            },
                        },
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 10,
                            Children = { requireServiceHeader, headerSimilarity, new TextBlock { Text = "%", VerticalAlignment = VerticalAlignment.Center } },
                        },
                        separateContentVariants,
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            HorizontalAlignment = HorizontalAlignment.Right,
                            Spacing = 8,
                            Children = { cancelButton, createButton },
                        },
                    },
                },
            },
        };

        limitSubpages.IsCheckedChanged += (_, _) =>
            maximumSubpage.IsEnabled = limitSubpages.IsChecked == true;
        requireServiceHeader.IsCheckedChanged += (_, _) =>
            headerSimilarity.IsEnabled = requireServiceHeader.IsChecked == true;
        RecoverySquashOptions? result = null;
        createButton.Click += (_, _) =>
        {
            result = new RecoverySquashOptions
            {
                MinimumBodyRows = (int)(minimumRows.Value ?? 3),
                MaximumSubpage = limitSubpages.IsChecked == true
                    ? (int)(maximumSubpage.Value ?? 99)
                    : null,
                StandardDecimalPagesOnly = standardPages.IsChecked == true,
                MinimumReceptions = (int)(minimumReceptions.Value ?? 1),
                KeepInfrequentlyReceivedRows = keepInfrequentlyReceivedRows.IsChecked == true,
                SeparateContentVariants = separateContentVariants.IsChecked == true,
                RequireServiceHeader = requireServiceHeader.IsChecked == true,
                MinimumHeaderSimilarityPercent = (int)(headerSimilarity.Value ?? 60),
            };
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        return result;
    }

    private async void OnCreateSquashedStreamClicked(object? sender, RoutedEventArgs e)
    {
        if (!_broadcastFileOpen || _broadcastPackets.Count == 0 || _squashPaneEstablished) return;

        RecoverySquashOptions? options = await ShowRecoverySquashOptionsAsync();
        if (options is null) return;

        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Width = 420,
            Height = 18,
        };
        var progressText = new TextBlock { Text = "Preparing recovery…" };
        var cancelButton = new Button
        {
            Content = "Cancel",
            Width = 90,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var dialog = new Window
        {
            Title = "Create squashed stream",
            SizeToContent = SizeToContent.WidthAndHeight,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 12,
                Children = { progressText, progressBar, cancelButton },
            },
        };
        using var cancellation = new CancellationTokenSource();
        bool operationFinished = false;
        cancelButton.Click += (_, _) =>
        {
            cancelButton.IsEnabled = false;
            progressText.Text = "Cancelling…";
            cancellation.Cancel();
            dialog.Close();
        };
        dialog.Closing += (_, _) =>
        {
            if (!operationFinished)
                cancellation.Cancel();
        };

        IProgress<(string phase, int completed, int total)> progress =
            new Progress<(string phase, int completed, int total)>(state =>
        {
            progressBar.Maximum = Math.Max(state.total, 1);
            progressBar.Value = Math.Clamp(state.completed, 0, Math.Max(state.total, 1));
            int percent = state.total > 0 ? state.completed * 100 / state.total : 0;
            progressText.Text = $"{state.phase}… {state.completed} / {state.total} ({percent}%)";
        });

        dialog.Show(this);
        await Task.Yield();
        try
        {
            int rangeStart = Math.Clamp(
                _broadcastRangeStartPacket, 0, _broadcastPackets.Count);
            int rangeEndExclusive = Math.Clamp(
                _broadcastRangeEndPacketExclusive ?? _broadcastPackets.Count,
                rangeStart,
                _broadcastPackets.Count);
            List<byte[]> recoveryPackets = _broadcastPackets
                .Skip(rangeStart)
                .Take(rangeEndExclusive - rangeStart)
                .ToList();
            var packets = await Task.Run(() => RecoverySquasher.Build(
                recoveryPackets,
                options,
                (phase, completed, total) => progress.Report((phase, completed, total)),
                cancellation.Token));
            operationFinished = true;
            dialog.Close();

            if (packets.Count == 0)
            {
                await ShowMessageAsync("Create squashed stream", "No recoverable pages were found in the broadcast.");
                return;
            }

            await using var stream = new MemoryStream(packets.Count * 42);
            foreach (byte[] packet in packets)
                await stream.WriteAsync(packet);
            stream.Position = 0;
            await LoadSquashStreamAsync(stream, filePath: null);
            _squashFilePath = null;
            _squashPaneEstablished = true;
            UpdateSquashFileFooter();
            SetSquashDirty(true);
            UpdateWorkspacePaneVisibility();
            FitWindowToContent();
        }
        catch (OperationCanceledException)
        {
            operationFinished = true;
            dialog.Close();
        }
        catch (Exception ex)
        {
            operationFinished = true;
            dialog.Close();
            await ShowMessageAsync("Squash recovery failed", ex.Message);
        }
    }

    private async void OnApplySquashedRepairsClicked(object? sender, RoutedEventArgs e)
    {
        if (!_broadcastFileOpen || _broadcastPackets.Count == 0
            || !_squashFileOpen || _squashStore.TotalInstanceCount == 0)
            return;

        int rangeStart = Math.Clamp(_broadcastRangeStartPacket, 0, _broadcastPackets.Count);
        int rangeEndExclusive = Math.Clamp(
            _broadcastRangeEndPacketExclusive ?? _broadcastPackets.Count,
            rangeStart,
            _broadcastPackets.Count);
        int paddingSlots = _broadcastPackets
            .Skip(rangeStart)
            .Take(rangeEndExclusive - rangeStart)
            .Count(packet => TeletextPacket.IsPadding(packet));
        if (!await ConfirmApplySquashedRepairsAsync(paddingSlots)) return;

        IReadOnlyList<TeletextPage> repairs = _squashStore.AllInstances
            .Select(instance => instance.Page)
            .ToList();
        BroadcastBackPropagationResult result;
        try
        {
            result = await Task.Run(() =>
                BroadcastBackPropagator.Apply(
                    _broadcastPackets, repairs, rangeStart, rangeEndExclusive));
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not apply squashed repairs", ex.Message);
            return;
        }

        if (result.ReplacedPackets == 0)
        {
            await ShowMessageAsync(
                "Apply squashed repairs",
                "No matching full broadcast packets needed to be changed.");
            return;
        }

        _broadcastPackets.Clear();
        _broadcastPackets.AddRange(result.Packets);
        _broadcastHasAppliedRepairs = true;
        _broadcastStreamIdentity = AnalyzeTeletextStreamIdentity(_broadcastPackets);
        ReindexActiveBroadcastRange();
        BroadcastInfoText.Text = "Full broadcast — repairs applied in selected range";
        UpdateSaveCapturedStreamMenuVisibility();
        UpdateNavigationButtons();
        UpdateWindowAndPaneTitles();
        SaveSessionState();

        await ShowMessageAsync(
            "Squashed repairs applied",
            $"Updated {result.ReplacedPackets:N0} packet occurrence(s) across "
            + $"{result.MatchedPageTransmissions:N0} matching page transmission(s).\n\n"
            + $"Only the active sample range was changed. All {_broadcastPackets.Count:N0} "
            + "full broadcast slots remain loaded; "
            + $"{result.PaddingSlots:N0} empty line-aware slots, stayed in their original positions. "
            + "Use File > Save repaired captured stream to save the repaired copy.");
    }

    private async Task<bool> ConfirmApplySquashedRepairsAsync(int paddingSlots)
    {
        bool apply = false;
        var cancelButton = new Button { Content = "Cancel", Width = 90, IsCancel = true };
        var applyButton = new Button
        {
            Content = "Apply repairs",
            Width = 155,
            IsDefault = true,
        };
        string alignmentText = paddingSlots > 0
            ? $"The full broadcast contains {paddingSlots:N0} empty VBI slots; every slot will remain at exactly the same index."
            : "No empty VBI slots were detected. Packet order and packet count will still remain unchanged, but exact missing-line timing cannot be reconstructed.";
        var dialog = new Window
        {
            Title = "Apply squashed repairs to full broadcast",
            Width = 570,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Matching occurrences of edited squashed pages inside the active sample range will replace the corresponding full broadcast body, enhancement and Fastext packets. Occurrences outside the range remain untouched. Original header routing, subcode/control flags, date and clock are preserved.",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = alignmentText,
                        Foreground = Brushes.LightGray,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = "The opened source file will not be overwritten. Repairs stay in memory and can be saved explicitly as a repaired captured stream.",
                        Foreground = Brushes.LightGray,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, applyButton },
                    },
                },
            },
        };
        cancelButton.Click += (_, _) => dialog.Close();
        applyButton.Click += (_, _) => { apply = true; dialog.Close(); };
        await dialog.ShowDialog(this);
        return apply;
    }

    private async void OnNativeSwapSubpagesClicked(object? sender, EventArgs e) =>
        await ShowSwapSubpagesAsync();

    private async void OnSwapSubpagesClicked(object? sender, RoutedEventArgs e) =>
        await ShowSwapSubpagesAsync();

    private async Task ShowSwapSubpagesAsync()
    {
        if (!TryGetSquashAddress(out var address))
        {
            await ShowMessageAsync("Swap subpages", "Select a page in the squashed document first.");
            return;
        }
        int[] subpages = _squashStore.GetKnownSubpages(address.magazine, address.page).ToArray();
        if (subpages.Length < 2)
        {
            await ShowMessageAsync("Swap subpages", "This squashed page needs at least two subpages to swap.");
            return;
        }

        var left = new ComboBox { ItemsSource = subpages.Select(FormatSubpageLabel).ToArray(), SelectedIndex = Array.IndexOf(subpages, address.subpage), HorizontalAlignment = HorizontalAlignment.Stretch };
        var right = new ComboBox { ItemsSource = subpages.Select(FormatSubpageLabel).ToArray(), SelectedIndex = Array.FindIndex(subpages, value => value != address.subpage), HorizontalAlignment = HorizontalAlignment.Stretch };
        var leftPreview = new TeletextGridControl { IsHitTestVisible = false, SuppressFlash = true };
        var rightPreview = new TeletextGridControl { IsHitTestVisible = false, SuppressFlash = true };
        var swap = new Button { Content = "Swap", MinWidth = 90 };
        var cancel = new Button { Content = "Cancel", MinWidth = 90 };
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,*"), ColumnSpacing = 16 };
        StackPanel Side(ComboBox picker, TeletextGridControl preview) => new()
        {
            Spacing = 10,
            Children = { picker, new Viewbox { Child = preview, Stretch = Stretch.Uniform, Height = 250 } },
        };
        columns.Children.Add(Side(left, leftPreview));
        var arrow = new TextBlock { Text = "↔", FontSize = 24, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(arrow, 1);
        columns.Children.Add(arrow);
        var rightSide = Side(right, rightPreview);
        Grid.SetColumn(rightSide, 2);
        columns.Children.Add(rightSide);
        var dialog = new Window
        {
            Title = "Swap subpages", Width = 850, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = $"Squashed page {address.magazine}{address.page:X2} — select two subpages to exchange their addresses." },
                    columns,
                    new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10, Children = { cancel, swap } },
                },
            },
        };
        void Refresh()
        {
            leftPreview.Page = left.SelectedIndex >= 0 ? _squashStore.GetInstances(address.magazine, address.page, subpages[left.SelectedIndex])[0].Page : null;
            rightPreview.Page = right.SelectedIndex >= 0 ? _squashStore.GetInstances(address.magazine, address.page, subpages[right.SelectedIndex])[0].Page : null;
            swap.IsEnabled = left.SelectedIndex >= 0 && right.SelectedIndex >= 0 && left.SelectedIndex != right.SelectedIndex;
        }
        left.SelectionChanged += (_, _) => Refresh();
        right.SelectionChanged += (_, _) => Refresh();
        bool confirmed = false;
        cancel.Click += (_, _) => dialog.Close();
        swap.Click += (_, _) => { confirmed = true; dialog.Close(); };
        Refresh();
        await dialog.ShowDialog(this);
        if (!confirmed) return;

        int first = subpages[left.SelectedIndex];
        int second = subpages[right.SelectedIndex];
        if (!_squashStore.SwapSubpages(address.magazine, address.page, first, second)) return;
        foreach (int subpage in new[] { first, second })
        foreach (var instance in _squashStore.GetInstances(address.magazine, address.page, subpage))
        {
            // Undo states belong to the content and must retain its new address.
            if (_pageHistories.TryGetValue(instance.Page, out var history))
                foreach (var state in history.States)
                    if (state.Rows[0] is { Length: 42 } header)
                        PageStore.RewriteSubpageHeader(header, subpage);
        }
        _blockBrowseAddress = null;
        _flashRollAddress = null;
        _structuralDirty = true;
        SelectSquashAddress(address);
        SquashGrid.InvalidateVisual();
        UpdateDirtyFromHistories();
        UpdateSquashFileFooter();
    }

    private async void OnNewPageClicked(object? sender, RoutedEventArgs e) =>
        await CreateNewPageAsync();

    private async Task CreateNewPageAsync()
    {
        var choice = await ShowNewPageDialogAsync();
        if (choice is not { } address) return;

        if (_squashStore.GetInstances(address.magazine, address.page, address.subpage).Count > 0)
        {
            await ShowPageAlreadyExistsAsync(address);
            return;
        }

        AddBlankSquashPage(address.magazine, address.page, address.subpage);
        _lastAddedCombinedPage = (address.magazine << 8) | address.page;
        _lastAddedSubpage = address.subpage;
        _squashPaneEstablished = true;
        _structuralDirty = true;
        ShowSquashEditor();
        PopulateSquashPageCombo();
        SelectSquashAddress(address);
        UpdateSquashFileFooter();
        UpdateDirtyFromHistories();
    }

    private async void OnDeletePageClicked(object? sender, RoutedEventArgs e)
    {
        if (!TryGetSquashAddress(out var current)
            || _squashStore.GetInstances(current.magazine, current.page, current.subpage).Count == 0)
            return;

        if (!await ConfirmDeletePageAsync(current)) return;

        var oldAddresses = _squashStore.GetKnownAddresses().ToList();
        int oldIndex = oldAddresses.FindIndex(address => address == current);
        var removed = _squashStore.RemoveAddress(current.magazine, current.page, current.subpage);
        foreach (var instance in removed)
        {
            MarkSourcePacketsDeleted(instance.Page);
            _pageHistories.Remove(instance.Page);
        }

        _structuralDirty = true;
        if (_squashStore.TotalInstanceCount == 0)
        {
            AddBlankSquashPage(1, 0x00, 0x0000);
            PopulateSquashPageCombo();
            SelectSquashAddress((1, 0x00, 0x0000));
        }
        else
        {
            var target = oldIndex > 0 ? oldAddresses[oldIndex - 1] : oldAddresses[1];
            PopulateSquashPageCombo();
            SelectSquashAddress(target);
        }

        UpdateDirtyFromHistories();
        UpdateSquashFileFooter();
        UpdateUndoToolbar();
        UpdateNavigationButtons();
    }

    private void ShowSquashEditor()
    {
        _squashFileOpen = true;
        SquashInfoText.IsVisible = true;
        SquashEditToolbar.IsVisible = true;
        SquashGrid.IsActive = true;
        BroadcastGrid.IsActive = false;
        UpdateWorkspacePaneVisibility();
        UpdateSquashAddressToolbarVisibility();
        FitWindowToContent();
    }

    private void InitializeBlankSquashDocument()
    {
        _squashPage = AddBlankSquashPage(1, 0x00, 0x0000);
        PopulateSquashPageCombo();
        SelectSquashAddress((1, 0x00, 0x0000));
        ShowSquashEditor();
        _structuralDirty = false;
        MarkHistoriesSaved();
        UpdateSquashFileFooter();
    }

    private TeletextPage AddBlankSquashPage(int magazine, int pageNumber, int subpage)
    {
        var page = new TeletextPage
        {
            Magazine = magazine,
            PageNumber = pageNumber,
            SubPage = subpage,
        };
        var instance = new PageInstance
        {
            Magazine = magazine,
            PageNumber = pageNumber,
            Subpage = subpage,
            Page = page,
        };

        for (int row = 0; row < 25; row++)
            PageAssembler.ApplyRow(page, row, CreateBlankPacket(page, row));

        _squashStore.AddInstance(instance);
        EnsurePageHistory(page);
        return page;
    }

    private async Task<(int magazine, int page, int subpage)?> ShowNewPageDialogAsync(
        (int magazine, int page, int subpage)? copySource = null)
    {
        var pageInput = new NumericUpDown
        {
            Minimum = 0x100,
            Maximum = 0x8FF,
            Increment = 1,
            Width = 130,
            TextConverter = new HexNumericConverter(3),
        };
        var subpageInput = new NumericUpDown
        {
            Minimum = 0,
            Maximum = 0x1FFF,
            Increment = 1,
            Width = 130,
            TextConverter = new HexNumericConverter(4, packedSubpage: true),
        };
        pageInput.Value = copySource is { } source ? (source.magazine << 8) | source.page : _lastAddedCombinedPage;
        int initialPage = decimal.ToInt32(pageInput.Value ?? _lastAddedCombinedPage);
        subpageInput.Value = UnpackSubpage(copySource is not null
            && _lastCopySubpages.TryGetValue(initialPage, out int rememberedSubpage)
                ? rememberedSubpage : copySource?.subpage ?? _lastAddedSubpage);
        var okButton = new Button { Content = copySource is null ? "Add" : "OK", Width = 90 };
        var cancelButton = new Button { Content = "Cancel", Width = 90 };
        (int magazine, int page, int subpage)? result = null;

        var dialog = new Window
        {
            Title = copySource is null ? "New teletext page" : "Copy to squash",
            Width = 390,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = "Enter hexadecimal page and subpage numbers." },
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        RowDefinitions = new RowDefinitions("Auto,Auto"),
                        RowSpacing = 10,
                        Children =
                        {
                            new TextBlock { Text = "Page (100–8FF)", VerticalAlignment = VerticalAlignment.Center },
                            pageInput,
                            new TextBlock { Text = "Subpage (0000–3F7F)", VerticalAlignment = VerticalAlignment.Center, [Grid.RowProperty] = 1 },
                            subpageInput,
                        }
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, okButton },
                    }
                }
            }
        };
        dialog.Opened += (_, _) =>
        {
            int displayedCombinedPage = decimal.ToInt32(pageInput.Value ?? _lastAddedCombinedPage);
            pageInput.PropertyChanged += (_, change) =>
            {
                if (change.Property != NumericUpDown.ValueProperty || pageInput.Value is not { } value)
                    return;

                int combinedPage = decimal.ToInt32(value);
                if (combinedPage == displayedCombinedPage)
                    return;

                displayedCombinedPage = combinedPage;
                subpageInput.Value = copySource is not null
                    && _lastCopySubpages.TryGetValue(combinedPage, out int remembered)
                        ? UnpackSubpage(remembered) : 0;
            };
        };
        Grid.SetColumn(pageInput, 1);
        Grid.SetColumn(subpageInput, 1);
        Grid.SetRow(subpageInput, 1);
        okButton.Click += (_, _) =>
        {
            int combined = decimal.ToInt32(pageInput.Value ?? 0x100);
            result = ((combined >> 8) & 0x0F, combined & 0xFF,
                HexNumericConverter.PackSubpage(subpageInput.Value ?? 0));
            if (copySource is not null)
                _lastCopySubpages[combined] = result.Value.subpage;
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        return result;
    }

    private static decimal UnpackSubpage(int packedSubpage) =>
        (packedSubpage & 0x7F) | ((packedSubpage >> 1) & 0x1F80);

    private async Task ShowPageAlreadyExistsAsync((int magazine, int page, int subpage) address)
    {
        await ShowMessageAsync(
            "Page already exists",
            $"Page {address.magazine}{address.page:X2}, subpage {address.subpage:X4}, already exists.");
    }

    private async Task<bool> ConfirmDeletePageAsync((int magazine, int page, int subpage) address, bool overwrite = false)
    {
        bool confirmed = false;
        var yesButton = new Button
        {
            Content = "Yes",
            Width = 90,
            Background = new SolidColorBrush(Color.Parse("#B42318")),
            Foreground = Brushes.White,
        };
        var noButton = new Button { Content = "No", Width = 90 };
        var dialog = new Window
        {
            Title = overwrite ? "Overwrite teletext page" : "Delete teletext page",
            Width = 430,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = overwrite
                            ? $"Page {address.magazine}{address.page:X2}, subpage {address.subpage:X4}, already exists. Overwrite it with this new copy?"
                            : $"Permanently delete page {address.magazine}{address.page:X2}, subpage {address.subpage:X4}?",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { noButton, yesButton },
                    }
                }
            }
        };
        yesButton.Click += (_, _) => { confirmed = true; dialog.Close(); };
        noButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
        return confirmed;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var closeButton = new Button
        {
            Content = "OK",
            Width = 80,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    closeButton,
                }
            }
        };
        closeButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private async Task<bool> ConfirmOpenPartialVbiAsync(long packetCount)
    {
        bool open = false;
        var discardButton = new Button
        {
            Content = "Discard",
            Width = 90,
            Background = new SolidColorBrush(Color.Parse("#B42318")),
            Foreground = Brushes.White,
        };
        var openButton = new Button { Content = "Open partial", Width = 110 };
        var dialog = new Window
        {
            Title = "VBI deconvolution aborted",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Deconvolution was aborted, but {packetCount:N0} Teletext packets were recovered. Open or save the partial capture?",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { discardButton, openButton },
                    },
                },
            },
        };
        discardButton.Click += (_, _) => dialog.Close();
        openButton.Click += (_, _) => { open = true; dialog.Close(); };
        await dialog.ShowDialog(this);
        return open;
    }

    private async Task<bool> OfferDriverDetectedPresetAsync(long packetCount)
    {
        bool createPreset = false;
        var laterButton = new Button { Content = "Not now", Width = 90, IsCancel = true };
        var createButton = new Button { Content = "Create preset…", Width = 125, IsDefault = true };
        var dialog = new Window
        {
            Title = "Driver settings detected",
            Width = 510,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Recovered {packetCount:N0} Teletext packets using the driver-reported VBI format. Create a reusable capture-card preset with the detected sample rate, line length and field count?",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { laterButton, createButton },
                    },
                },
            },
        };
        laterButton.Click += (_, _) => dialog.Close();
        createButton.Click += (_, _) => { createPreset = true; dialog.Close(); };
        await dialog.ShowDialog(this);
        return createPreset;
    }

    private ComboBox CreateRawVbiStorageCombo()
    {
        List<LiveRawVbiStorageItem> rawVbiStorageItems =
        [
            new(LiveRawVbiStorage.None, "Do not store raw VBI data"),
            new(LiveRawVbiStorage.TemporaryFile, "Store raw VBI to temp file to save later"),
            new(LiveRawVbiStorage.SpecificLocation, "Store raw VBI to specific location"),
        ];
        LiveRawVbiStorage savedRawVbiStorage = _sessionState.LiveRawVbiStorageMode
            ?? (_sessionState.RecordRawVbiToDisk == true
                ? LiveRawVbiStorage.TemporaryFile
                : LiveRawVbiStorage.None);
        var rawVbiStorageCombo = new ComboBox
        {
            ItemsSource = rawVbiStorageItems,
            SelectedItem = rawVbiStorageItems.FirstOrDefault(item => item.Storage == savedRawVbiStorage)
                ?? rawVbiStorageItems[0],
            Width = 300,
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(
            rawVbiStorageCombo,
            "Keeps the complete raw sample stream, either in a temporary file that can be saved when capture stops or in a file chosen before capture starts");
        return rawVbiStorageCombo;
    }

    private static LiveRawVbiStorage SelectedRawVbiStorageOf(ComboBox combo) =>
        (combo.SelectedItem as LiveRawVbiStorageItem)?.Storage ?? LiveRawVbiStorage.None;

    private async Task<string?> PickLiveRawVbiDestinationAsync(Window owner)
    {
        IStorageFile? destination = await SaveFilePickerRememberingFolderAsync(
            new FilePickerSaveOptions
            {
                Title = "Store raw VBI capture",
                SuggestedFileName = $"live-{DateTime.Now:yyyyMMdd-HHmmss}.vbi",
                DefaultExtension = "vbi",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Raw VBI sample stream")
                    {
                        Patterns = new[] { "*.vbi", "*.bin" },
                    },
                },
            },
            owner);
        if (destination is null) return null;
        if (!destination.Path.IsFile)
        {
            await ShowMessageAsync("Store raw VBI capture", "The selected destination is not a local file.");
            return null;
        }
        return destination.Path.LocalPath;
    }

    private async Task<LiveCaptureCompletionChoice> ShowLiveCaptureCompletionDialogAsync(
        string? rawCapturePath,
        string? storedRawCapturePath,
        long packetCount,
        int? autoStopNoTeletextMinutes = null)
    {
        LiveCaptureCompletionChoice choice = LiveCaptureCompletionChoice.Discard;
        bool hasRawCapture = rawCapturePath is not null && File.Exists(rawCapturePath);
        bool hasStoredRawCapture = storedRawCapturePath is not null && File.Exists(storedRawCapturePath);
        string resultText = hasStoredRawCapture
            ? packetCount > 0
                ? $"Recovered {packetCount:N0} Teletext packets. The raw VBI capture was stored to {storedRawCapturePath}. Open the decoded stream or discard it."
                : $"No Teletext packets were recovered. The raw VBI capture was stored to {storedRawCapturePath} for later analysis."
            : packetCount > 0
            ? hasRawCapture
                ? $"Recovered {packetCount:N0} Teletext packets. You can save the raw VBI capture, then open the decoded stream or discard everything."
                : $"Recovered {packetCount:N0} Teletext packets. Raw VBI recording was disabled; open the decoded stream or discard everything."
            : hasRawCapture
                ? "No Teletext packets were recovered. You can still save the raw VBI capture for later analysis."
                : "No Teletext packets were recovered. Raw VBI recording was disabled for this capture.";
        if (autoStopNoTeletextMinutes is { } timeoutMinutes)
        {
            string duration = timeoutMinutes == 1
                ? "1 minute"
                : $"{timeoutMinutes} minutes";
            resultText = $"Capture stopped automatically after {duration} without a decoded Teletext packet.\n\n{resultText}";
        }
        var saveRawButton = new Button
        {
            Content = "Save VBI file…",
            Width = 120,
            IsEnabled = hasRawCapture,
            IsVisible = !hasStoredRawCapture,
        };
        if (!hasRawCapture)
            ToolTip.SetTip(saveRawButton, "Raw VBI recording was disabled for this capture");
        var discardButton = new Button
        {
            Content = "Discard all",
            Width = 100,
            Background = new SolidColorBrush(Color.Parse("#B42318")),
            Foreground = Brushes.White,
        };
        var openButton = new Button
        {
            Content = "Open decoded .t42",
            Width = 145,
            IsEnabled = packetCount > 0,
        };
        var dialog = new Window
        {
            Title = autoStopNoTeletextMinutes is null
                ? "Live VBI capture complete"
                : "Live VBI capture stopped automatically",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = resultText,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
                        ColumnSpacing = 8,
                        Children = { saveRawButton, discardButton, openButton },
                    },
                },
            },
        };
        Grid.SetColumn(discardButton, 2);
        Grid.SetColumn(openButton, 3);

        saveRawButton.Click += async (_, _) =>
        {
            if (rawCapturePath is null) return;
            saveRawButton.IsEnabled = false;
            try
            {
                IStorageFile? destination = await SaveFilePickerRememberingFolderAsync(
                    new FilePickerSaveOptions
                    {
                        Title = "Save raw VBI capture",
                        SuggestedFileName = $"live-{DateTime.Now:yyyyMMdd-HHmmss}.vbi",
                        DefaultExtension = "vbi",
                        FileTypeChoices = new[]
                        {
                            new FilePickerFileType("Raw VBI sample stream")
                            {
                                Patterns = new[] { "*.vbi", "*.bin" },
                            },
                        },
                    });
                string? destinationPath = destination?.Path.IsFile == true
                    ? destination.Path.LocalPath
                    : null;
                if (destination is not null && destinationPath is null)
                {
                    await ShowMessageAsync("Save raw VBI capture", "The selected destination is not a local file.");
                    return;
                }
                if (destinationPath is not null)
                {
                    File.Copy(rawCapturePath, destinationPath, overwrite: true);
                    saveRawButton.Content = "Save VBI again…";
                }
            }
            catch (Exception ex)
            {
                await ShowMessageAsync("Could not save raw VBI capture", ex.Message);
            }
            finally
            {
                saveRawButton.IsEnabled = true;
            }
        };
        discardButton.Click += (_, _) => dialog.Close();
        openButton.Click += (_, _) =>
        {
            choice = LiveCaptureCompletionChoice.OpenDecoded;
            dialog.Close();
        };
        await dialog.ShowDialog(this);
        return choice;
    }

    private async Task<bool> ConfirmSaveLiveDecodedCaptureAsync(long packetCount)
    {
        bool save = false;
        var noButton = new Button { Content = "No, keep Untitled", Width = 140 };
        var yesButton = new Button { Content = "Save decoded .t42…", Width = 150 };
        var dialog = new Window
        {
            Title = "Save decoded live capture?",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"The decoded full stream is open as Untitled ({packetCount:N0} packets). Save it as a .t42 file?",
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { noButton, yesButton },
                    },
                },
            },
        };
        noButton.Click += (_, _) => dialog.Close();
        yesButton.Click += (_, _) => { save = true; dialog.Close(); };
        await dialog.ShowDialog(this);
        return save;
    }

    private async Task SaveOpenedLiveDecodedCaptureAsync(string temporaryOutput, string? sourceFilePath = null)
    {
        _broadcastStreamIdentity = AnalyzeTeletextStreamIdentity(_broadcastPackets);
        IStorageFile? destination = await SaveFilePickerRememberingFolderAsync(
            new FilePickerSaveOptions
            {
                Title = sourceFilePath is null ? "Save decoded live capture" : "Save deconvolved T42 capture (Cancel to keep Untitled)",
                SuggestedFileName = SuggestedTeletextFileName(
                    _broadcastStreamIdentity,
                    sourceFilePath is null
                        ? $"live-{DateTime.Now:yyyyMMdd-HHmmss}.t42"
                        : $"{Path.GetFileNameWithoutExtension(sourceFilePath)}.t42"),
                DefaultExtension = "t42",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Raw Teletext packet stream")
                    {
                        Patterns = new[] { "*.t42" },
                    },
                },
            });
        string? destinationPath = destination?.Path.IsFile == true
            ? destination.Path.LocalPath
            : null;
        if (destination is not null && destinationPath is null)
        {
            await ShowMessageAsync("Save decoded live capture", "The selected destination is not a local file.");
            return;
        }
        if (destinationPath is null) return;
        if (sourceFilePath is not null && string.Equals(
                Path.GetFullPath(destinationPath), Path.GetFullPath(sourceFilePath),
                StringComparison.OrdinalIgnoreCase))
        {
            await ShowMessageAsync("Save deconvolved capture", "The output file cannot be the same as the source VBI capture.");
            return;
        }

        try
        {
            File.Copy(temporaryOutput, destinationPath, overwrite: true);
            _broadcastFilePath = destinationPath;
            BroadcastFilePathText.Text = FormatFileFooter(
                destinationPath, _store.TotalInstanceCount);
            UpdateWindowAndPaneTitles();
            await RememberFileAsync(destinationPath, broadcast: true);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not save decoded live capture", ex.Message);
        }
    }

    private async Task ShowEnhancementErrorAsync(
        string title,
        string message,
        TeletextPage page)
    {
        if (!message.Contains("uncorrectable triplet", StringComparison.OrdinalIgnoreCase))
        {
            await ShowMessageAsync(title, message);
            return;
        }

        var corrupt = page.EnhancementPackets
            .OrderBy(packet => packet.DesignationCode)
            .SelectMany(packet => packet.Triplets.Select(triplet => (Packet: packet, Triplet: triplet)))
            .FirstOrDefault(item => item.Triplet.UncorrectableError);
        if (corrupt.Packet is null)
        {
            await ShowMessageAsync(title, message);
            return;
        }

        bool deleteTriplet = false;
        var okButton = new Button { Content = "OK", Width = 80 };
        var deleteButton = new Button
        {
            Content = "Delete triplet",
            Width = 120,
            Background = new SolidColorBrush(Color.Parse("#B42318")),
            Foreground = Brushes.White,
        };
        var dialog = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { okButton, deleteButton },
                    },
                },
            },
        };
        okButton.Click += (_, _) => dialog.Close();
        deleteButton.Click += (_, _) =>
        {
            deleteTriplet = true;
            dialog.Close();
        };
        await dialog.ShowDialog(this);

        if (!deleteTriplet) return;
        EnsurePageHistory(page);
        if (!PageAssembler.DeleteEnhancementTriplet(
                page,
                corrupt.Packet,
                corrupt.Triplet.TripletNumber))
            return;

        CommitPageEdit(page);
        UpdateEnhancementList(page);
        SquashGrid.InvalidateVisual();
    }

    private void MarkSourcePacketsDeleted(TeletextPage page)
    {
        int headerIndex = page.RawRowPacketIndices[0];
        if (headerIndex < 0 || headerIndex >= _squashPackets.Count) return;

        for (int index = headerIndex; index < _squashPackets.Count; index++)
        {
            if (!TryDecodePacketAddress(_squashPackets[index], out int magazine, out int row))
                continue;
            if (index > headerIndex && magazine == page.Magazine && row == 0)
                break;
            if (magazine == page.Magazine)
                _deletedSquashPacketIndices.Add(index);
        }
    }

    private static bool TryDecodePacketAddress(byte[] packet, out int magazine, out int row)
    {
        magazine = row = 0;
        if (packet.Length != 42) return false;
        var low = Hamming.Decode84(packet[0]);
        var high = Hamming.Decode84(packet[1]);
        if (low.UncorrectableError || high.UncorrectableError) return false;
        int address = low.Value | (high.Value << 4);
        row = (address >> 3) & 0x1F;
        int magazineBits = address & 0x07;
        magazine = magazineBits == 0 ? 8 : magazineBits;
        return true;
    }

    private async void OnSaveClicked(object? sender, RoutedEventArgs e) => await SaveSquashAsync(forcePicker: false);
    private async void OnSaveAsClicked(object? sender, RoutedEventArgs e) => await SaveSquashAsync(forcePicker: true);
    private async void OnSaveCapturedStreamClicked(object? sender, RoutedEventArgs e) =>
        await SaveCapturedStreamAsync();

    private async Task<bool> SaveCapturedStreamAsync()
    {
        if (!HasUnsavedCapturedStream()) return false;

        _broadcastStreamIdentity = AnalyzeTeletextStreamIdentity(_broadcastPackets);
        IStorageFile? destination = await SaveFilePickerRememberingFolderAsync(
            new FilePickerSaveOptions
            {
                Title = _broadcastHasAppliedRepairs
                    ? "Save repaired captured stream"
                    : "Save captured full broadcast stream",
                SuggestedFileName = SuggestedTeletextFileName(
                    _broadcastStreamIdentity,
                    $"captured-stream-{DateTime.Now:yyyyMMdd-HHmmss}.t42"),
                DefaultExtension = "t42",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Raw Teletext packet stream")
                    {
                        Patterns = new[] { "*.t42" },
                    },
                },
            });
        string? destinationPath = destination?.Path.IsFile == true
            ? destination.Path.LocalPath
            : null;
        if (destination is not null && destinationPath is null)
        {
            await ShowMessageAsync("Save captured stream", "The selected destination is not a local file.");
            return false;
        }
        if (destinationPath is null) return false;

        try
        {
            await using (var output = new FileStream(
                             destinationPath, FileMode.Create, FileAccess.Write,
                             FileShare.None, 1024 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                foreach (byte[] packet in _broadcastPackets)
                    await output.WriteAsync(packet);
                await output.FlushAsync();
            }

            _broadcastFilePath = destinationPath;
            _sessionState.BroadcastFilePath = destinationPath;
            _broadcastHasAppliedRepairs = false;
            BroadcastFilePathText.Text = FormatFileFooter(
                destinationPath, _store.TotalInstanceCount);
            UpdateWindowAndPaneTitles();
            await RememberFileAsync(destinationPath, broadcast: true);
            SaveSessionState();
            return true;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not save captured stream", ex.Message);
            return false;
        }
    }

    private static string? FindFfmpegExecutable()
    {
        string executableName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(OperatingSystem.IsMacOS()
                ? new[] { "/opt/homebrew/bin", "/usr/local/bin" }
                : Array.Empty<string>())
            .Distinct(StringComparer.Ordinal);

        foreach (string directory in directories)
        {
            try
            {
                string candidate = Path.Combine(directory, executableName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private void RefreshFfmpegPath()
    {
        string? automaticPath = FindFfmpegExecutable();
        _ffmpegFoundAutomatically = automaticPath is not null;
        _ffmpegPath = automaticPath;
        if (_ffmpegPath is null
            && !string.IsNullOrWhiteSpace(_sessionState.FfmpegPath)
            && File.Exists(_sessionState.FfmpegPath))
        {
            _ffmpegPath = _sessionState.FfmpegPath;
        }
    }

    private async Task<List<VideoEncoderChoice>> GetFfmpegVideoEncodersAsync()
    {
        if (_ffmpegPath is null) return new List<VideoEncoderChoice>();
        var startInfo = new ProcessStartInfo(_ffmpegPath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-encoders");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start FFmpeg.");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        string output = (await stdoutTask) + "\n" + (await stderrTask);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(output.Trim());

        return output.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 7 && line[0] == 'V')
            .Select(line => line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length >= 2 && parts[1] != "=")
            .Select(parts => new VideoEncoderChoice(parts[1], parts.Length > 2 ? parts[2].Trim() : string.Empty))
            .GroupBy(encoder => encoder.Name, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(encoder => encoder.Name, StringComparer.Ordinal)
            .ToList();
    }

    private List<TeletextPage> GetVideoExportPages(out TeletextGridControl grid)
    {
        grid = SquashGrid;
        return _squashStore.GetKnownAddresses()
            .Select(address => _squashStore.GetInstances(address.magazine, address.page, address.subpage))
            .Where(instances => instances.Count > 0)
            .Select(instances => instances[0].Page)
            .ToList();
    }

    private async void OnExportVideoClicked(object? sender, RoutedEventArgs e)
    {
        if (!SquashPaneGrid.IsVisible) return;

        if (_ffmpegPath is null)
        {
            await ShowMessageAsync(
                "FFmpeg required",
                "FFmpeg is required for video export. If FFmpeg is installed but was not detected, set its location in Preferences.");
            return;
        }

        List<TeletextPage> pages = GetVideoExportPages(out TeletextGridControl grid);
        if (pages.Count == 0)
        {
            await ShowMessageAsync("Export video", "Video export is available for a squashed capture.");
            return;
        }

        List<VideoEncoderChoice> encoders;
        try
        {
            encoders = await GetFfmpegVideoEncodersAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("FFmpeg encoder detection failed", ex.Message);
            return;
        }
        if (encoders.Count == 0)
        {
            await ShowMessageAsync("Export video", "FFmpeg did not report any video encoders.");
            return;
        }

        string[] popularEncoderNames =
        [
            "libx264", "h264_videotoolbox",
            "libx265", "hevc_videotoolbox",
            "libsvtav1", "libaom-av1", "av1_videotoolbox",
            "libvpx-vp9", "prores_ks", "mpeg4",
        ];
        var encodersByName = encoders.ToDictionary(encoder => encoder.Name, StringComparer.Ordinal);
        List<VideoEncoderChoice> offeredEncoders = popularEncoderNames
            .Where(encodersByName.ContainsKey)
            .Select(name => encodersByName[name])
            .Take(10)
            .ToList();
        if (offeredEncoders.Count == 0)
            offeredEncoders = encoders.Take(10).ToList();

        var encoderCombo = new ComboBox { ItemsSource = offeredEncoders, Width = 390 };
        encoderCombo.SelectedItem = offeredEncoders.FirstOrDefault(encoder =>
                string.Equals(encoder.Name, _sessionState.VideoEncoder, StringComparison.Ordinal))
            ?? offeredEncoders[0];
        var durationInput = new NumericUpDown
        {
            Minimum = 0.5m,
            Maximum = 60m,
            Increment = 0.5m,
            Value = (decimal)Math.Clamp(_sessionState.VideoSecondsPerPage ?? 5.0, 0.5, 60.0),
            Width = 135,
        };
        var animateFlashCheck = new CheckBox
        {
            Content = "Animate flashing content",
            IsChecked = _sessionState.VideoAnimateFlash ?? true,
        };
        var resolutionCombo = new ComboBox
        {
            ItemsSource = new[] { "Original (600 px high)", "HD (1080 px high)" },
            SelectedIndex = Math.Clamp(_sessionState.VideoResolutionIndex ?? 0, 0, 1),
            Width = 190,
        };
        var aspectCombo = new ComboBox
        {
            ItemsSource = new[] { "Original aspect (16:15)", "Stretch to 4:3" },
            SelectedIndex = Math.Clamp(_sessionState.VideoAspectIndex ?? 0, 0, 1),
            Width = 190,
        };
        var exportButton = new Button { Content = "Choose output…", Width = 120, IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", Width = 90, IsCancel = true };
        (VideoEncoderChoice Encoder, double Seconds, bool AnimateFlash, int Width, int Height)? settings = null;
        var settingsDialog = new Window
        {
            Title = "Export teletext video",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = $"Exporting {pages.Count} page(s) with FFmpeg." },
                    new StackPanel { Spacing = 5, Children = { new TextBlock { Text = "Video encoder" }, encoderCombo } },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new TextBlock { Text = "Seconds per page", VerticalAlignment = VerticalAlignment.Center },
                            durationInput,
                        }
                    },
                    animateFlashCheck,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new StackPanel { Spacing = 5, Children = { new TextBlock { Text = "Resolution" }, resolutionCombo } },
                            new StackPanel { Spacing = 5, Children = { new TextBlock { Text = "Aspect ratio" }, aspectCombo } },
                        }
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancelButton, exportButton },
                    }
                }
            }
        };
        exportButton.Click += (_, _) =>
        {
            if (encoderCombo.SelectedItem is not VideoEncoderChoice encoder) return;
            bool hd = resolutionCombo.SelectedIndex == 1;
            bool fourByThree = aspectCombo.SelectedIndex == 1;
            int height = hd ? 1080 : 600;
            int width = fourByThree ? (hd ? 1440 : 800) : (hd ? 1152 : 640);
            settings = (
                encoder,
                decimal.ToDouble(durationInput.Value ?? 5m),
                animateFlashCheck.IsChecked == true,
                width,
                height);
            _sessionState.VideoEncoder = encoder.Name;
            _sessionState.VideoSecondsPerPage = settings.Value.Seconds;
            _sessionState.VideoAnimateFlash = settings.Value.AnimateFlash;
            _sessionState.VideoResolutionIndex = resolutionCombo.SelectedIndex;
            _sessionState.VideoAspectIndex = aspectCombo.SelectedIndex;
            SaveSessionState();
            settingsDialog.Close();
        };
        cancelButton.Click += (_, _) => settingsDialog.Close();
        await settingsDialog.ShowDialog(this);
        if (settings is not { } selected) return;

        _squashStreamIdentity = AnalyzeTeletextStreamIdentity(BuildSquashOutputPackets());
        using var outputFile = await SaveFilePickerRememberingFolderAsync(new FilePickerSaveOptions
        {
            Title = "Save teletext video",
            SuggestedFileName = SuggestedTeletextFileName(
                _squashStreamIdentity,
                "teletext-video.mkv",
                extension: "mkv"),
            DefaultExtension = "mkv",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Matroska video")
                {
                    Patterns = new[] { "*.mkv" },
                    MimeTypes = new[] { "video/x-matroska" },
                },
                FilePickerFileTypes.All,
            }
        });
        if (outputFile is null) return;
        if (!outputFile.Path.IsFile)
        {
            await ShowMessageAsync("Export video", "FFmpeg export requires a local output file.");
            return;
        }

        await ExportVideoWithFfmpegAsync(
            grid,
            pages,
            selected.Encoder.Name,
            selected.Seconds,
            selected.AnimateFlash,
            selected.Width,
            selected.Height,
            GetCurrentVideoBookmarks(grid),
            outputFile.Path.LocalPath);
    }

    private IReadOnlyList<VideoBookmarkEntry> GetCurrentVideoBookmarks(TeletextGridControl grid)
    {
        if (grid == BroadcastGrid) return Array.Empty<VideoBookmarkEntry>();
        string? path = grid == BroadcastGrid ? _broadcastFilePath : _squashFilePath;
        if (string.IsNullOrWhiteSpace(path)) return Array.Empty<VideoBookmarkEntry>();
        RecentFileEntry? file = _sessionState.RecentFiles.FirstOrDefault(entry =>
            string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase));
        return file?.VideoBookmarks is { } bookmarks
            ? bookmarks
            : Array.Empty<VideoBookmarkEntry>();
    }

    private async Task ExportVideoWithFfmpegAsync(
        TeletextGridControl grid,
        IReadOnlyList<TeletextPage> pages,
        string encoder,
        double secondsPerPage,
        bool animateFlash,
        int outputWidth,
        int outputHeight,
        IReadOnlyList<VideoBookmarkEntry> bookmarks,
        string outputPath)
    {
        const double flashPhaseSeconds = 0.5;
        double totalDuration = secondsPerPage * pages.Count;
        int totalImages = pages.Count * (animateFlash ? 2 : 1);
        string tempDirectory = Path.Combine(Path.GetTempPath(), $"teletext-video-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);

        var progressText = new TextBlock { Text = "Rendering video frames…", HorizontalAlignment = HorizontalAlignment.Center };
        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Width = 400, Height = 18 };
        var abortButton = new Button { Content = "Abort", Width = 90, HorizontalAlignment = HorizontalAlignment.Right };
        using var cancellation = new CancellationTokenSource();
        abortButton.Click += (_, _) =>
        {
            abortButton.IsEnabled = false;
            abortButton.Content = "Aborting…";
            cancellation.Cancel();
        };
        var progressDialog = new Window
        {
            Title = "Exporting video",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 14,
                Children = { progressText, progressBar, abortButton },
            }
        };
        progressDialog.Show(this);

        try
        {
            // Give the native window/compositor a chance to paint the dialog before
            // the first synchronous PNG render starts.
            await Task.Delay(50, cancellation.Token);
            int renderedImages = 0;
            var pageImages = new List<(string Visible, string? Hidden)>();
            for (int pageIndex = 0; pageIndex < pages.Count; pageIndex++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                TeletextPage page = pages[pageIndex];
                string visiblePath = Path.Combine(tempDirectory, $"page-{pageIndex:D5}-visible.png");
                progressText.Text = $"Creating frame {renderedImages + 1} of {totalImages}…";
                await Task.Delay(1, cancellation.Token);
                await using (var stream = File.Create(visiblePath))
                {
                    grid.SaveScreenshotPng(
                        stream,
                        page,
                        animateFlash: animateFlash,
                        flashVisible: true,
                        outputWidth: outputWidth,
                        outputHeight: outputHeight);
                    await stream.FlushAsync();
                }
                renderedImages++;
                progressBar.Value = renderedImages * 50.0 / totalImages;

                string? hiddenPath = null;
                if (animateFlash)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    hiddenPath = Path.Combine(tempDirectory, $"page-{pageIndex:D5}-hidden.png");
                    progressText.Text = $"Creating frame {renderedImages + 1} of {totalImages}…";
                    await Task.Delay(1, cancellation.Token);
                    await using var stream = File.Create(hiddenPath);
                    grid.SaveScreenshotPng(
                        stream,
                        page,
                        animateFlash: true,
                        flashVisible: false,
                        outputWidth: outputWidth,
                        outputHeight: outputHeight);
                    await stream.FlushAsync();
                    renderedImages++;
                    progressBar.Value = renderedImages * 50.0 / totalImages;
                }
                pageImages.Add((visiblePath, hiddenPath));
                await Task.Delay(1, cancellation.Token);
            }

            var concat = new StringBuilder();
            string? lastImage = null;
            foreach (var images in pageImages)
            {
                double remaining = secondsPerPage;
                int phase = 0;
                while (remaining > 0.0001)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    string image = animateFlash && phase % 2 == 1 ? images.Hidden! : images.Visible;
                    double segmentDuration = animateFlash
                        ? Math.Min(flashPhaseSeconds, remaining)
                        : remaining;
                    concat.AppendLine($"file '{image}'");
                    concat.AppendLine($"duration {segmentDuration.ToString("0.###", CultureInfo.InvariantCulture)}");
                    lastImage = image;
                    remaining -= segmentDuration;
                    phase++;
                }
            }
            // The concat demuxer ignores the final duration unless the last image
            // is repeated once without a duration directive.
            concat.AppendLine($"file '{lastImage}'");
            string concatPath = Path.Combine(tempDirectory, "timeline.ffconcat");
            await File.WriteAllTextAsync(concatPath, concat.ToString(), cancellation.Token);

            progressText.Text = $"Encoding with {encoder}…";
            var startInfo = new ProcessStartInfo(_ffmpegPath!)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string argument in new[]
            {
                "-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0",
                "-i", concatPath, "-r", "2", "-c:v", encoder,
                "-pix_fmt", "yuv420p", "-progress", "pipe:1", "-nostats", outputPath,
            })
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start FFmpeg.");
            using var cancellationRegistration = cancellation.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch { }
            });
            Task<string> errorTask = process.StandardError.ReadToEndAsync();
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                if ((line.StartsWith("out_time_us=", StringComparison.Ordinal)
                        || line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                    && long.TryParse(line.AsSpan(12), out long elapsedMicroseconds))
                {
                    double elapsedSeconds = elapsedMicroseconds / 1_000_000.0;
                    progressBar.Value = 50 + Math.Min(elapsedSeconds / totalDuration, 1.0) * 50;
                    progressText.Text = $"Encoding {Math.Min(elapsedSeconds, totalDuration):0.0} of {totalDuration:0.0} seconds…";
                }
            }
            await process.WaitForExitAsync();
            cancellation.Token.ThrowIfCancellationRequested();
            string error = await errorTask;
            if (process.ExitCode != 0)
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "FFmpeg encoding failed." : error.Trim());

            progressDialog.Close();
            string bookmarkText = BuildVideoBookmarkText(pages, bookmarks, secondsPerPage);
            await ShowVideoExportCompleteAsync(outputPath, bookmarkText);
        }
        catch (OperationCanceledException)
        {
            progressDialog.Close();
            try { File.Delete(outputPath); } catch { }
            await ShowMessageAsync("Video export aborted", "The video export was cancelled.");
        }
        catch (Exception ex)
        {
            progressDialog.Close();
            await ShowMessageAsync("Video export failed", ex.Message);
        }
        finally
        {
            try { Directory.Delete(tempDirectory, recursive: true); } catch { }
        }
    }

    private static string BuildVideoBookmarkText(
        IReadOnlyList<TeletextPage> pages,
        IReadOnlyList<VideoBookmarkEntry> bookmarks,
        double secondsPerPage)
    {
        var lines = new List<(int Seconds, string Text)>();
        foreach (VideoBookmarkEntry bookmark in bookmarks)
        {
            int pageIndex = pages.ToList().FindIndex(page =>
                page.Magazine == bookmark.Magazine
                && page.PageNumber == bookmark.Page
                && page.SubPage == bookmark.Subpage);
            if (pageIndex < 0 || string.IsNullOrWhiteSpace(bookmark.Name)) continue;
            int seconds = Math.Max(0, (int)Math.Round(pageIndex * secondsPerPage));
            TimeSpan time = TimeSpan.FromSeconds(seconds);
            string timestamp = time.TotalHours >= 1
                ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}"
                : $"{time.Minutes:00}:{time.Seconds:00}";
            string address = $"{bookmark.Magazine}{bookmark.Page:X2}";
            if (bookmark.Subpage != 0) address += $"-{bookmark.Subpage:X4}";
            lines.Add((seconds, $"{timestamp} ({address}) - {bookmark.Name}"));
        }
        return string.Join(Environment.NewLine, lines.OrderBy(line => line.Seconds).Select(line => line.Text));
    }

    private async Task ShowVideoExportCompleteAsync(string outputPath, string bookmarkText)
    {
        var closeButton = new Button { Content = "OK", Width = 80, IsDefault = true };
        var bookmarkBox = new TextBox
        {
            Text = bookmarkText,
            AcceptsReturn = true,
            IsReadOnly = true,
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            Width = 560,
            MinHeight = 120,
            MaxHeight = 300,
        };
        var dialog = new Window
        {
            Title = "Video export complete",
            Width = 620,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = $"Video saved to:\n{outputPath}", TextWrapping = global::Avalonia.Media.TextWrapping.Wrap },
                    new TextBlock { Text = "Page bookmarks (select and copy):", FontWeight = FontWeight.SemiBold },
                    bookmarkBox,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { closeButton },
                    },
                }
            }
        };
        closeButton.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private async void OnExportScreenshotClicked(object? sender, RoutedEventArgs e)
    {
        TeletextGridControl? grid = IsActiveGrid();
        if (grid?.Page is not { } page)
        {
            await ShowMessageAsync("Export screenshot", "There is no current page to export.");
            return;
        }

        string pageAddress = $"{page.Magazine:X1}{page.PageNumber:X2}-{page.SubPage:X4}";
        var file = await SaveFilePickerRememberingFolderAsync(new FilePickerSaveOptions
        {
            Title = "Export current teletext page as PNG",
            SuggestedFileName = $"teletext-{pageAddress}.png",
            DefaultExtension = "png",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("PNG image")
                {
                    Patterns = new[] { "*.png" },
                    MimeTypes = new[] { "image/png" },
                    AppleUniformTypeIdentifiers = new[] { "public.png" },
                }
            }
        });

        if (file is null) return;

        try
        {
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            grid.SaveScreenshotPng(stream);
            await stream.FlushAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Screenshot export failed", ex.Message);
        }
    }

    private async void OnExportCurrentPageT42Clicked(object? sender, RoutedEventArgs e)
    {
        TeletextGridControl? grid = IsActiveGrid();
        if (grid?.Page is not { } page)
        {
            await ShowMessageAsync("Export T42 page", "There is no current page to export.");
            return;
        }

        if (grid == BroadcastGrid)
            EnsureBroadcastEnhancementsLoaded(page);

        string pageAddress = $"{page.Magazine:X1}{page.PageNumber:X2}-{page.SubPage:X4}";
        string? sourcePath = grid == BroadcastGrid ? _broadcastFilePath : _squashFilePath;
        string sourceName = string.IsNullOrWhiteSpace(sourcePath)
            ? "teletext"
            : Path.GetFileNameWithoutExtension(sourcePath);
        var file = await SaveFilePickerRememberingFolderAsync(new FilePickerSaveOptions
        {
            Title = "Export current teletext page as T42",
            SuggestedFileName = $"{sourceName}-{pageAddress}.t42",
            DefaultExtension = "t42",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Raw 42-byte teletext page")
                {
                    Patterns = new[] { "*.t42" },
                },
            },
        });
        if (file is null) return;

        try
        {
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            foreach (byte[] packet in BuildSinglePageOutputPackets(page))
                await stream.WriteAsync(packet);
            await stream.FlushAsync();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("T42 page export failed", ex.Message);
        }
    }

    private static IReadOnlyList<byte[]> BuildSinglePageOutputPackets(TeletextPage page)
    {
        var packets = new List<byte[]>(28 + page.EnhancementPackets.Count);
        for (int row = 0; row < 25; row++)
            packets.Add((byte[])(page.RawRows[row] ?? CreateBlankPacket(page, row)).Clone());

        if (page.RawRows[25] is { } row25)
            packets.Add((byte[])row25.Clone());
        foreach (EnhancementPacket enhancement in page.EnhancementPackets.OrderBy(packet => packet.DesignationCode))
            packets.Add((byte[])enhancement.RawPacket.Clone());
        if (page.FastextPacket is { } fastext)
            packets.Add((byte[])fastext.Clone());
        return packets;
    }

    private async void OnBatchExportScreenshotsClicked(object? sender, RoutedEventArgs e)
    {
        List<TeletextPage> pages = _squashStore.GetKnownAddresses()
            .Select(address => _squashStore.GetInstances(address.magazine, address.page, address.subpage))
            .Where(instances => instances.Count > 0)
            .Select(instances => instances[0].Page)
            .ToList();
        if (pages.Count == 0)
        {
            await ShowMessageAsync("Batch screenshot export", "There are no pages to export.");
            return;
        }

        var folders = await OpenFolderPickerRememberingFolderAsync(new FolderPickerOpenOptions
        {
            Title = "Choose folder for batch screenshots",
            AllowMultiple = false,
        });
        using var folder = folders.Count > 0 ? folders[0] : null;
        if (folder is null) return;

        var progressText = new TextBlock
        {
            Text = $"Exporting 0 of {pages.Count}...",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = pages.Count,
            Width = 380,
            Height = 18,
        };
        var progressDialog = new Window
        {
            Title = "Batch screenshot export",
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 14,
                Children = { progressText, progressBar },
            },
        };
        progressDialog.Show(this);

        int exported = 0;
        try
        {
            for (int index = 0; index < pages.Count; index++)
            {
                string fileName = $"{index + 1}.png";
                using var file = await folder.GetFileAsync(fileName)
                    ?? await folder.CreateFileAsync(fileName)
                    ?? throw new IOException($"Could not create {fileName}.");
                await using var stream = await file.OpenWriteAsync();
                if (stream.CanSeek) stream.SetLength(0);
                SquashGrid.SaveScreenshotPng(stream, pages[index]);
                await stream.FlushAsync();

                exported = index + 1;
                progressBar.Value = exported;
                progressText.Text = $"Exporting {exported} of {pages.Count}...";
                await Task.Delay(1);
            }
        }
        catch (Exception ex)
        {
            progressDialog.Close();
            await ShowMessageAsync(
                "Batch screenshot export failed",
                $"Exported {exported} of {pages.Count} images.\n\n{ex.Message}");
            return;
        }

        progressDialog.Close();
        await ShowMessageAsync(
            "Batch screenshot export complete",
            $"Exported {exported} PNG images to the selected folder.");
    }

    private async Task<bool> SaveSquashAsync(bool forcePicker)
    {
        if (!forcePicker && !string.IsNullOrWhiteSpace(_squashFilePath)
            && Path.IsPathRooted(_squashFilePath))
        {
            await using var directStream = File.Create(_squashFilePath);
            await WriteSquashCaptureAsync(directStream);
            MarkHistoriesSaved();
            return true;
        }

        // Recalculate from the Squashed grid's actual output so transferred or
        // edited headers affect its own suggested name. Never inherit metadata
        // from the Full Broadcast pane: each grid owns an independent identity.
        _squashStreamIdentity = AnalyzeTeletextStreamIdentity(BuildSquashOutputPackets());
        var file = await SaveFilePickerRememberingFolderAsync(new FilePickerSaveOptions
        {
            Title = "Save squashed T42 capture",
            SuggestedFileName = SuggestedTeletextFileName(
                _squashStreamIdentity,
                string.IsNullOrWhiteSpace(_squashFilePath)
                    ? "squashed.t42"
                    : Path.GetFileName(_squashFilePath),
                "Squashed"),
            DefaultExtension = "t42",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Raw 42-byte teletext capture") { Patterns = new[] { "*.t42" } }
            }
        });

        if (file is null) return false;

        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await WriteSquashCaptureAsync(stream);

        string displayPath = file.Path.IsFile ? file.Path.LocalPath : file.Path.ToString();
        _squashFilePath = displayPath;
        UpdateSquashFileFooter();
        MarkHistoriesSaved();
        await RememberFileAsync(file.Path.IsFile ? file.Path.LocalPath : null, broadcast: false);
        return true;
    }

    private async Task WriteSquashCaptureAsync(Stream stream)
    {
        foreach (var packet in BuildSquashOutputPackets())
            await stream.WriteAsync(packet);

        await stream.FlushAsync();
    }

    private IReadOnlyList<byte[]> BuildSquashOutputPackets()
    {
        // A brand-new recovery page has no source capture. Emit a complete 25-packet
        // Level-1 page so every display row has a byte-level representation.
        if (_squashPackets.Count == 0)
        {
            var unsourcedPages = _squashStore.AllInstances.Select(instance => instance.Page).ToList();
            if (unsourcedPages.Count == 0)
                unsourcedPages.Add(_squashPage);

            var newPagePackets = new List<byte[]>(unsourcedPages.Count * 25);
            foreach (var page in unsourcedPages)
            {
                for (int row = 0; row < 25; row++)
                    newPagePackets.Add((byte[])(page.RawRows[row]
                        ?? CreateBlankPacket(page, row)).Clone());
                if (page.RawRows[25] is { } crc) newPagePackets.Add((byte[])crc.Clone());
                foreach (var enhancement in page.EnhancementPackets.OrderBy(packet => packet.DesignationCode))
                    newPagePackets.Add((byte[])enhancement.RawPacket.Clone());
                foreach (var charset in page.EffectiveCharacterSetPackets)
                    newPagePackets.Add((byte[])charset.RawPacket.Clone());
                if (page.FastextPacket is { } fastext)
                    newPagePackets.Add((byte[])fastext.Clone());
            }
            return newPagePackets;
        }

        var output = _squashPackets.Select(packet => (byte[])packet.Clone()).ToList();
        var pages = _squashStore.AllInstances.Select(instance => instance.Page).ToList();
        if (!pages.Any(page => ReferenceEquals(page, _squashPage)))
            pages.Add(_squashPage);

        var insertAfter = new Dictionary<int, List<byte[]>>();
        var appendedPages = new List<byte[]>();

        foreach (var page in pages)
        {
            int anchor = page.RawRowPacketIndices
                .Concat(page.EnhancementPackets.Select(packet => packet.PacketIndex))
                .Concat(page.EffectiveCharacterSetPackets.Select(packet => packet.PacketIndex))
                .Append(page.FastextPacketIndex)
                .Where(index => index >= 0)
                .DefaultIfEmpty(-1)
                .Max();

            // A page created after opening a capture has no mapped source packets;
            // append it as a complete page, beginning with its header.
            if (anchor < 0)
            {
                var completePage = appendedPages;
                for (int row = 0; row < 25; row++)
                    completePage.Add((byte[])(page.RawRows[row]
                        ?? CreateBlankPacket(page, row)).Clone());
                if (page.RawRows[25] is { } crc) completePage.Add((byte[])crc.Clone());
                foreach (var enhancement in page.EnhancementPackets.OrderBy(packet => packet.DesignationCode))
                    completePage.Add((byte[])enhancement.RawPacket.Clone());
                foreach (var charset in page.EffectiveCharacterSetPackets)
                    completePage.Add((byte[])charset.RawPacket.Clone());
                if (page.FastextPacket is { } completeFastext)
                    completePage.Add((byte[])completeFastext.Clone());
                continue;
            }

            foreach (var enhancement in page.EnhancementPackets.OrderBy(packet => packet.DesignationCode))
            {
                if (enhancement.PacketIndex >= 0 && enhancement.PacketIndex < output.Count)
                {
                    output[enhancement.PacketIndex] = (byte[])enhancement.RawPacket.Clone();
                }
                else
                {
                    if (!insertAfter.TryGetValue(anchor, out var newEnhancements))
                        insertAfter[anchor] = newEnhancements = new List<byte[]>();
                    newEnhancements.Add((byte[])enhancement.RawPacket.Clone());
                }
            }

            foreach (var charset in page.EffectiveCharacterSetPackets)
            {
                if (charset.PacketIndex >= 0 && charset.PacketIndex < output.Count)
                    output[charset.PacketIndex] = (byte[])charset.RawPacket.Clone();
                else
                {
                    if (!insertAfter.TryGetValue(anchor, out var newCharacterSets))
                        insertAfter[anchor] = newCharacterSets = new List<byte[]>();
                    newCharacterSets.Add((byte[])charset.RawPacket.Clone());
                }
            }

            if (page.FastextPacket is { } fastext)
            {
                if (page.FastextPacketIndex >= 0 && page.FastextPacketIndex < output.Count)
                {
                    output[page.FastextPacketIndex] = (byte[])fastext.Clone();
                }
                else
                {
                    if (!insertAfter.TryGetValue(anchor, out var newFastextPackets))
                        insertAfter[anchor] = newFastextPackets = new List<byte[]>();
                    newFastextPackets.Add((byte[])fastext.Clone());
                }
            }

            for (int row = 0; row < 25; row++)
            {
                var raw = page.RawRows[row];
                if (raw is null) continue;

                int packetIndex = page.RawRowPacketIndices[row];
                if (packetIndex >= 0 && packetIndex < output.Count)
                {
                    output[packetIndex] = (byte[])raw.Clone();
                }
                else
                {
                    if (!insertAfter.TryGetValue(anchor, out var missingRows))
                        insertAfter[anchor] = missingRows = new List<byte[]>();
                    missingRows.Add((byte[])raw.Clone());
                }
            }
        }

        if (insertAfter.Count == 0 && _deletedSquashPacketIndices.Count == 0)
        {
            output.AddRange(appendedPages);
            return RemovePaddingPackets(output);
        }

        var expanded = new List<byte[]>(output.Count + insertAfter.Values.Sum(rows => rows.Count));
        for (int index = 0; index < output.Count; index++)
        {
            if (!_deletedSquashPacketIndices.Contains(index))
                expanded.Add(output[index]);
            if (!_deletedSquashPacketIndices.Contains(index)
                && insertAfter.TryGetValue(index, out var additions))
                expanded.AddRange(additions);
        }
        expanded.AddRange(appendedPages);
        return RemovePaddingPackets(expanded);
    }

    private static IReadOnlyList<byte[]> RemovePaddingPackets(List<byte[]> packets)
    {
        if (!packets.Any(packet => TeletextPacket.IsPadding(packet))) return packets;
        return packets
            .Where(packet => !TeletextPacket.IsPadding(packet))
            .ToList();
    }

    private void OnExitClicked(object? sender, RoutedEventArgs e) => Close();

    private static TeletextPage MakeDemoPage()
    {
        var page = new TeletextPage { Magazine = 1, PageNumber = 0x00 };
        WriteText(page, 0, 0, "TELETEXT EDITOR - DEMO", TeletextColor.Yellow);
        WriteText(page, 0, 2, "Open a .t42 capture via File > Open to get started.", TeletextColor.Cyan);
        return page;
    }

    private static void WriteText(TeletextPage page, int x, int y, string text, TeletextColor color)
    {
        for (int i = 0; i < text.Length && x + i < 40; i++)
        {
            var cell = page.Grid[x + i, y];
            cell.Character = text[i];
            cell.Foreground = color;
            page.Grid[x + i, y] = cell;
        }
    }
}
