# TeletextRecoveReese

Cross-platform tool for teletext recovery, developed with AI tools.<br>
Capture VBI, deconvolve and restore teletext from tapes all in one cross-platform GUI application.

<p align="left">
  <a href="https://github.com/sdosenn/TeletextRecoveReese/releases/tag/0.9.6-beta">
    <img src="https://img.shields.io/badge/Download_latest_release-0.9.6_beta-2ea44f?style=for-the-badge&logo=github" alt="Download TeletextRecoveReese 0.9.6 beta">
  </a>
</p>

<img width="2077" height="1127" alt="TeletextRecoveReese preview" src="https://github.com/user-attachments/assets/e39f6cd2-db11-4bca-8855-79368a0717a3" />


## Realtime VBI capture and deconvolving chain
Deconvolve data in real time and see teletext in the exact moment on the tape that's playing.<br>
No need to store data to disk and separately deconvolve it later. Do it all in one pass.<br>
Raw VBI can be stored for preservation if needed.<br>
You can also hot swap tapes to quickly date taped broadcasts.<br>

<img width="1994" height="1112" alt="TeletextRecoveReese preview" src="https://github.com/user-attachments/assets/1d6dc10f-723d-4a6a-a966-86c267077234" />


## Decoding methods
**Pattern matching** compares the signal with patterns trained for the selected tape format<br>(VHS, VHS composite, VHS RF tap, Betamax, Grundig 2x4).<br>
It requires a graphic card with OpenCL support.<br>Any GPU made in the past 10 years should generally work but newer the GPU the better.<br>
<br>
**MLSE (adaptive)** learns the signal of every line from the tape itself and finds the most likely bits, without trained patterns.<br>
It runs fast enough for live capture on CPU and reads worn tapes better, especially RF tap captures.

## How to achieve the cleanest and the best possible capture?
Do a RF tap on the VCR and combine [OxideRF](https://github.com/sdosenn/OxideRF) and TeletextRecoveReese using MLSE.<br>
This combination works in realtime too.


## Supported capture cards

| Capture card | Windows | Linux | macOS |
| :--- | :---: | :---: | :---: |
| August VGB100 | ![Windows](https://img.shields.io/badge/Supported-brightgreen) | ![Linux](https://img.shields.io/badge/Supported-brightgreen) | ![macOS](https://img.shields.io/badge/Supported-brightgreen) |
| Elgato video capture | ![Windows](https://img.shields.io/badge/Supported-brightgreen) | ![Linux](https://img.shields.io/badge/Driver%20issues-orange) | ![macOS](https://img.shields.io/badge/Not%20supported-red) |
| SAA7131 PCI/USB | ![Windows](https://img.shields.io/badge/Supported-brightgreen) | ![Linux](https://img.shields.io/badge/Supported-brightgreen) | ![macOS](https://img.shields.io/badge/Not%20supported-red) |
| BT8x8 | ![Windows](https://img.shields.io/badge/Supported-orange) | ![Linux](https://img.shields.io/badge/Supported-brightgreen) | ![macOS](https://img.shields.io/badge/Not%20supported-red) |
| CX88 | ![Windows](https://img.shields.io/badge/Supported-orange) | ![Linux](https://img.shields.io/badge/Supported-brightgreen) | ![macOS](https://img.shields.io/badge/Not%20supported-red) |
## Capture card notes

### August VGB100
Officially this card is only supported up to Windows 10.<br>
Linux drivers have issues with freezing while reading VBI data.<br>
Use a provided built-in libusb usermode driver as of version 0.9.3-beta.<br>
This card lacks line TBC features so the signal from VHS tapes can be jittery.

<details>
<summary>Windows 10/11:</summary>

Before starting make sure that there are no installed drivers for the card.<br>
If the official drivers were installed at any point uninstall device and delete the drivers.<br><br>
<img width="412" height="107" alt="image" src="https://github.com/user-attachments/assets/ac02dcb9-8c04-4781-bfe5-e7fdcce073f6" /><br><br>
Download [Zadig](https://zadig.akeo.ie/) and run it.<br>
There should be 2 devices (Video Capture interface 0 and 1) with no drivers installed.<br><br>
<img width="562" height="245" alt="image" src="https://github.com/user-attachments/assets/ecfbe746-e2f0-4de1-8945-d74fab751359" /><br><br>
Select "WinUSB" and press "Install Driver" for both interfaces.<br><br>
<img width="562" height="245" alt="image" src="https://github.com/user-attachments/assets/8e5e608d-55b6-4722-8ef1-9caf39a9265c" /><br><br>
Device manager should now look like this:<br>
"Video Capture" devices should now be shown under "Universal Serial Bus controllers" with no exclamation marks.<br><br>
<img width="357" height="92" alt="image" src="https://github.com/user-attachments/assets/ff9f2c7c-b821-4a5f-8ca6-4bda6c14b01e" /><br><br>
August VGB100 usermode driver will now be available in the list to use.<br><br>
<img width="505" height="196" alt="image" src="https://github.com/user-attachments/assets/b06a2ebe-32d6-41c1-9f2e-ba994b0a71a7" />

</details>

For Linux make sure udev rules allow access to the USB device.<br>
For macOS install libusb via homebrew.

### Elgato video capture
Well supported on Windows with official drivers.<br>
Users reported driver issues on Linux.<br>
On macOS the VBI interface is not exposed.<br>
This card lacks line TBC features so the signal from VHS tapes can be jittery.

### SAA7131 based capture cards
Well supported on modern x64 Windows and a recommended route with desktop PCs.<br>
Supported on Linux but will experience frame drops if video and VBI is streamed at the same time.

### BT8x8 based capture cards
Supported on Linux but will experience frame drops if video and VBI is streamed at the same time.<br>
Lackluster support on modern x64 Windows, there are almost no modern drivers for these cards.<br>
They lack line TBC features so the signal from VHS tapes can be jittery.

### CX88 based capture cards
Well supported on Linux and can stream both video and VBI without frame dropps.<br>
May not have modern Windows drivers as those are Windows XP era cards.<br>
Use a sampling offset of 2 for these cards for better capture results.

## ☕ Support the recovery effort

Teletext recovery is a niche kind of digital archaeology. If TeletextRecoveReese
helps you rescue a few more pages from VHS noise, corruption, or an imperfect
broadcast capture, consider supporting its continued development.

Your support helps me spend more time on better restoration tools, faster and
simpler recovery workflows, broader compatibility, and reliable cross-platform
releases.

<p align="center">
  <a href="https://ko-fi.com/sinisinavideoteka">
    <img src="https://ko-fi.com/img/githubbutton_sm.svg" alt="Support TeletextRecoveReese on Ko-fi" height="36">
  </a>
</p>

Every recovered page is a small piece of broadcasting history that might
otherwise disappear. Thank you for helping keep the work moving.

## Highlights

- Inspect full broadcast captures.
- Import DVB teletext services directly from `.ts`, `.mts`, and `.m2ts` recordings.
- Compare every version of a page, subpage, row, or selected block.
- Restore good rows and blocks into a separate editable page.
- Edit text, mosaics, control codes, national subsets, and X/26 diacritics.
- Build a new squashed stream with configurable recovery filters.
- Export restored work as `.t42`, PNG screenshots, or video.
- Runs on Windows, macOS, and Linux.

## Workspace

The editor uses one or two synchronized panes:

- **Squashed / single page** — editable restoration result on the left.
- **Full broadcast** — read-only source capture on the right.

## Broadcast inspection

- Browse by magazine, page, subpage, and captured version.
- Use fast version buttons for direct selection and hover preview.
- Use **Flash Roll** to cycle all versions rapidly for visual comparison.
- Show control-code bytes and hexadecimal values directly in the grid.
- Show raw bytes across the complete current selection.
- Toggle X/26 diacritic markers only when they are needed.
- Inspect packet 8/30 status messages, UTC/local date and time,
  network ID and initial-page links via **Page → Broadcast service data…**.

## Restoration workflow

- Transfer any complete row from the broadcast into the squashed page.
- Select a block, hold `Shift`, and use `Left` / `Right` to browse that block
  through every broadcast version.
- Copy a broadcast selection directly into the same position on the left.
- Undo and redo independently for each restored page.
- Add or delete pages and subpages.

## Text, attributes, and mosaics

- Type directly into the editable 40 × 25 grid.
- Insert all Level 1 alpha and mosaic colours.
- Edit mosaic cells with the six Teletext mosaic keys.
- Choose the G0 national subset for the complete file.
- Choose a **Secondary G0 subset** for ESC switching.

## X/26 enhancements and diacritics

- Type supported precomposed letters as a G0 base character plus X/26 enhancement.
- Create, move, and delete Level 1.5 diacritics.
- Drag and drop a diacritic to another cell.
- Inspect X/26 packets and decoded triplets in the enhancements sidebar.
- Delete an individually selected triplet with undo support.

## Squash recovery

- Create a squashed stream directly from an open full broadcast using filters.
- Build consensus rows from repeated receptions and parity quality.
  
## Page bookmarks

- Add a bookmark to any restored page or subpage.
- Restore bookmarks when the same file is opened in a later session.
- Generate timestamp, page, subpage, and bookmark text after video export.

## Display and workflow options

- Choose any installed grid font; TIFAX is recommended.
- Move all three toolbars below the grids with **View > Toolbar on Bottom**.
- Show or hide the X/26 and page-bookmark sidebar sections.

## Export

- Save the restored result as raw `.t42` packets.
- Export the current page as a PNG screenshot.
- Batch-export every restored page as PNG.
- Export a sequence of pages as video through FFmpeg.

FFmpeg must be available on the system to use the video export feature.

## Keyboard shortcuts

Use `Ctrl` on Windows/Linux and `Cmd` on macOS.

| Shortcut | Action |
| --- | --- |
| `Ctrl/Cmd + O` | Open a squashed or single-page stream |
| `Ctrl/Cmd + S` | Save the restored stream |
| `Ctrl/Cmd + N` | Create a new page |
| `Ctrl/Cmd + C` | Copy the current cell or block |
| `Ctrl/Cmd + Shift + C` | Copy a broadcast block directly into the same position on the left |
| `Ctrl/Cmd + V` | Paste into the editable grid |
| `Ctrl/Cmd + Z` | Undo the current page edit |
| `Ctrl/Cmd + Shift + Z` | Redo the current page edit |
| `Arrow keys` | Move the active grid selection |
| `Shift + Left/Right` | Browse broadcast versions of the selected restoration block |
| `Backspace` | Clear the previous editable cell |
| `Enter` | Move to column 0 of the next row |
| `Q A Z W S X` | Toggle mosaic segments while editing a mosaic cell |
| `Shift + transfer-row click` | Pin or unpin the row guide |

## File format

### T42

- Raw sequence of 42-byte Teletext packets.
- Original packet data is preserved wherever possible during restoration.
- Line-aware captures use an all-zero 42-byte positional placeholder compatible
  with `vhs-teletext --keep-empty`; squashed exports omit those placeholders.

### DVB transport streams

- MPEG-TS and M2TS imports locate valid DVB teletext PES services automatically.
- Found EN 300 472 data units are converted directly to T42.

## Building from source

```bash
dotnet restore
dotnet run --project TeletextRecoveReese
```

Build the complete solution:

```bash
dotnet build TeletextRecoveReese.sln
```

## Command line options
Restore the previous session at startup:

```bash
dotnet run --project TeletextRecoveReese -- -loadlast
```

Explicitly start a new session at startup:

```bash
dotnet run --project TeletextRecoveReese -- -startnew
```

## Status

- Current development version: **0.9.5**
- Actively developed and used for real restoration work.
- Complete EN 300 706 coverage and broader interoperability testing are ongoing.
- Licensed under GPL-3.0.

## Thanks and inspiration

TeletextRecoveReese would not have been possible without the ideas, concepts, and
practical solutions demonstrated by these projects:

- **[Teletext Meddler](https://teletext.wiki.zxnet.co.uk/wiki/Teletext_Meddler)** —
  page restoration, version comparison, control-code inspection, and the idea that
  recovered captures deserve a purpose-built editor.
- **[QTeletextMaker](https://github.com/gkthemac/QTeletextMaker)** — Level 2.5 page
  authoring and a valuable reference point for X/26 enhancement editing.
- **[Teletext Recovery Editor](https://teletextarchaeologist.org/software/tre-documentation/)** —
  service-oriented recovery workflows, carousel handling, and restoration-focused
  page management.
- **[vhs-teletext](https://github.com/ali1234/vhs-teletext)** — the recovery and
  `.t42` toolchain that made large-scale VHS Teletext preservation practical.

Thanks to their respective authors and contributors for building the foundations, solving
hard problems, and sharing their work with the Teletext preservation community.
