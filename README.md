# Landing Recorder

A Windows desktop tool for **Microsoft Flight Simulator** that records your landings and lets you review them afterwards. It records:

- **flight data** from the simulator via SimConnect (pitch, elevator, height above ground, vertical speed, G-force, or any other simvar you configure), plus your **joystick axes**;
- a **video (with sound) of the simulator window**, kept in sync with the data.

After the flight, the data is drawn as a graph on top of the video. Drag across the graph to scrub through the landing frame by frame and read the exact values at any moment, including the touchdown moment.

![Reviewing a recorded landing: plot lines over the synced video, cursor just after touchdown](docs/screenshots/main-scrub.png)

---

## Contents

- [Requirements](#requirements)
- [Building from source](#building-from-source)
- [User manual](#user-manual)
  - [Main window overview](#main-window-overview)
  - [Connecting to the simulator](#connecting-to-the-simulator)
  - [Recording a landing](#recording-a-landing)
  - [Output files](#output-files)
  - [Reviewing a recording](#reviewing-a-recording)
  - [Runway view](#runway-view)
  - [The "Data & Scale" legend](#the-data--scale-legend)
  - [Adjusting line scales on the graph](#adjusting-line-scales-on-the-graph)
  - [Magnifier](#magnifier)
  - [Save, Load and Clean](#save-load-and-clean)
  - [Settings](#settings)
  - [Plot lines and formulas](#plot-lines-and-formulas)
  - [A recording's own plot lines](#a-recordings-own-plot-lines)
  - [Files next to the executable](#files-next-to-the-executable)
- [Known limitations](#known-limitations)
- [Project layout](#project-layout)

---

## Requirements

### To run

- Windows 10 (version 2004 or newer) or Windows 11, 64-bit. Video capture uses `Windows.Graphics.Capture`, and audio capture uses per-process WASAPI loopback.
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (x64).
- Microsoft Flight Simulator 2024, running on the same PC. MSFS 2020 uses the same SimConnect protocol and should also work, but it hasn't been tested.
- Optional: one or more DirectInput game controllers (stick, throttle, pedals…), if you want to record your inputs.

### To build

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or newer (it must be able to target `net8.0-windows10.0.19041.0`; the Windows SDK projection used for screen capture comes with the .NET SDK, so no separate Windows SDK install is needed).
- **MSFS 2024 SDK**, which provides the SimConnect managed wrapper. Install it from the simulator (Developer Mode → Help → SDK Installer) or from the MSFS SDK download page. The build looks for the files here by default:

  ```
  C:\MSFS2024SDK\SimConnect SDK\lib\managed\Microsoft.FlightSimulator.SimConnect.dll
  C:\MSFS2024SDK\SimConnect SDK\lib\SimConnect.dll
  ```

  If your SDK is installed somewhere else, set the `MSFS2024SDKPath` environment variable, or pass `-p:MSFS2024SDKPath=...`, pointing to the folder that contains `Microsoft.FlightSimulator.SimConnect.dll`. If the SDK is missing, the build stops with an error message that says how to fix it.

NuGet packages (SharpDX for DirectInput/Direct3D 11/Media Foundation, and the Windows SDK projection) are restored automatically.

## Building from source

The repository has no `.sln`. Run commands from the repository root, which contains `LandingRecorder.csproj`.

### Release build

```powershell
dotnet build -c Release
```

Output: `bin\Release\net8.0-windows10.0.19041.0\LandingRecorder.exe`. Run it from that folder.

If your SDK is not in the default location:

```powershell
dotnet build -c Release -p:MSFS2024SDKPath="D:\MSFS2024SDK\SimConnect SDK\lib\managed"
```

### Release package (folder to copy or distribute)

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

The `publish\` folder contains everything the app needs, including the native `SimConnect.dll`, apart from the .NET 8 Desktop Runtime. Zip the folder and copy it anywhere. To avoid needing the runtime on the target machine, use `--self-contained true` instead (the output is larger).

### Debug run and tests

```powershell
dotnet run                                       # build and start the app (Debug)
dotnet test LandingRecorder.Tests                # unit tests: formula engine, settings, recording files
dotnet run --project VideoCaptureManualTest      # manual check of the video/audio capture pipeline
```

Neither the tests nor the capture test harness need the MSFS SDK.

---

## User manual

### Main window overview

| Element | What it does |
|---|---|
| **Idle / Recording / Unsaved changes** | Shows whether a recording is in progress, or whether the recording on screen has plot line changes that aren't saved yet. |
| **SimConnect: connected / not connected** | Simulator connection status. The dot turns green when connected. |
| **Start recording / Stop recording** | Starts or stops a recording manually. Available only while connected to the simulator. |
| **Auto (100ft / +10s)** checkbox | Turns on automatic capture. The label shows the current start height and stop delay. See [Recording a landing](#recording-a-landing). |
| **Clean** | Clears the current data and video from the screen. Files on disk are not touched. Disabled while recording. |
| **Save** | Saves changed plot lines into the recording's own `.json` file. See [Save, Load and Clean](#save-load-and-clean). |
| **Load** | Opens a previously recorded JSON file, and its video if one is next to it. |
| **Plot lines** | Edits the plot lines stored in the recording on screen. See [A recording's own plot lines](#a-recordings-own-plot-lines). Disabled while recording or when there is no data. |
| **Settings** | Opens the [Settings](#settings) dialog. Disabled while recording. |
| Graph area | Video of the landing with the plot lines drawn on top. The time axis runs along the bottom. |
| **Data & Scale** panel | The legend: line visibility and Y scales. |
| Scrollbar under the graph | Scrolls through data longer than 30 seconds (the graph shows 30 s at a time). See [Reviewing a recording](#reviewing-a-recording). |
| **Play / Pause / Vol** | Video playback controls and volume. The "Vol" label is struck through when the volume is zero. |

### Connecting to the simulator

Start the app and MSFS in any order. The app tries to connect to SimConnect every 5 seconds until it succeeds, and reconnects automatically if the simulator is restarted. You don't need to do anything else. While it is not connected, you can still load and review earlier recordings.

### Recording a landing

There are two ways to record, and you can combine them.

**Manually:** press **Start recording**, fly, then press **Stop recording**. Recording starts and stops immediately, with no conditions.

**Automatically:** tick **Auto (…)**. Then:

1. When the aircraft **descends through the start height** above ground level (100 ft AGL by default), recording starts.
2. When the simulator reports **touchdown** (the aircraft's "on ground" flag changes from false to true), the app starts a timer.
3. A set number of **seconds after touchdown** (10 s by default), recording stops.

You can change both values in [Settings](#settings). The manual button still works in auto mode. For example, you can stop an auto-started recording early, or start one by hand before reaching the start height. With **Auto** unticked, nothing starts or stops by itself.

Auto capture doesn't start a recording while the **Settings** or **Plot lines** window is open, because their changes can't be applied during a recording. If you descend through the start height with one of them open, start the recording by hand.

The **touchdown moment** is always stored in the recording, in both modes, and appears on the graph as a dashed yellow vertical line.

During recording, the app stores one data point **per simulator frame**: the values of every variable used by the plot lines, plus the game controller axes read at the same moment. At 60 fps that's 60 points per second; when the frame rate varies, the points simply arrive at varying intervals, each with its own exact time, so nothing is skipped or recorded twice. Video of the simulator window is recorded at 60 fps alongside. The data and the video share one clock, and when a recording stops its data is aligned so that time 0 is the video's first frame.

There is **no length limit**. Points are stored compactly (roughly 55 MB per hour at 60 fps).

While recording, the data is also written to a `flight-….json.partial` file next to where the recording will be saved, about once a second. It's deleted when the recording is saved normally. If the app or the PC stops during a recording, the next start finds that file, turns it into a normal `.json` recording (named `…-recovered.json`, `…-recovered-2.json`… if that name is taken; existing files are never overwritten), and tells you. At most about a second of data is lost. The video of such a recording may be incomplete or unplayable.

### Output files

When a recording stops, its files are saved automatically to the **Save recordings to** folder from Settings (by default, **next to `LandingRecorder.exe`**), with names based on the time the recording started:

| File | Contents |
|---|---|
| `flight-YYYYMMDD-HHMMSS.mp4` | H.264 video of the simulator window, including the simulator's sound. At 1920×1080 and 60 fps it averages about 48 MB per minute including the sound (short peaks use up to twice that rate). Some graphics cards' encoders use less while the picture changes little, others don't. |
| `flight-YYYYMMDD-HHMMSS.json` | The recorded data, saved under the same name as the video. |

If video recording is turned off in Settings, or the simulator window can't be found, only the `.json` file is written. Nothing is saved if no data points were recorded.

The JSON file stores **raw values exactly as received** (`{"Variables": {name: units}, "Points": [{"TimeSeconds", "Values": {...}, "TouchdownSim"?, "Position"?}], "Runways"?, "PlotLines"?}`). Formulas are applied only when the data is displayed.

The file also stores its own **plot lines** (`PlotLines`): a copy of the default plot lines from Settings, taken when the recording started. A recording therefore displays the same on any PC, whatever that PC's settings and game controllers are. Later changes to the defaults in Settings don't affect existing recordings. To change how one recording is displayed, use [**Plot lines**](#a-recordings-own-plot-lines). Files from before plot lines were stored are displayed with the current defaults.

With **Record runway situation** on (the default), each point also has a `Position` (latitude/longitude, true heading, ground velocity north/east, wind, height above ground, on-ground flag), and the file lists the geometry of the runways near the flight under `Runways`. These are recorded no matter which plot lines are configured, and are used by the [runway view](#runway-view).

### Reviewing a recording

When a recording stops, or when you **Load** a file, the graph shows the data. If a matching `.mp4` exists next to the `.json`, the video appears behind the graph.

- The graph shows **at most 30 seconds at a time**. For longer data, use the **scrollbar under the graph** (its text shows which part you're looking at, e.g. `185.0–215.0 s of 300.0 s`), or hold **Shift** and turn the mouse wheel over the graph. Scrolling pauses the video if it's playing; **Play** continues from where it was. Data of 30 seconds or less is shown in full.
- While **recording**, the graph follows the latest data. Scroll back to look at earlier data; scroll to the end again to follow the latest data.
- **Click or drag on the graph** (left mouse button) to move the white cursor line. The video jumps to that moment, and every visible line shows a label with its value there, for example `Pitch 6.3°` or `AGL 2.4 ft`. The cursor also shows the time.
- **Play / Pause** play the video. The cursor follows playback, so the value labels update as the video runs. When the cursor gets near the right edge of the graph, the graph moves on by most of a page, so the cursor always stays in view and easy to grab. Pressing Play at the end of the video starts again from the beginning.
- The video stays paused while you drag, and audio is muted during the drag to avoid choppy sound. If the video was playing before the drag, playback resumes when you release the mouse button.
- The **dashed yellow line** marks the moment of touchdown.

Each line is scaled independently. Every line has its own minimum–maximum range mapped onto the full height of the graph. Values outside a line's range are drawn at the top or bottom edge, so a spike never goes off the graph.

### Runway view

![Runway view at touchdown on LIRF 07: the aircraft 697 ft past the aiming point, 7 ft right of the centerline](docs/screenshots/runway-view.png)

When the data contains positions (see **Record runway situation** in [Settings](#settings)), a top-down view of the runway appears in a band under the graph, and the graph gets shorter to make room for it. The runway is drawn left to right in the landing direction, from a margin before its start to a margin past its far end:

- the runway outline, with any displaced threshold shaded darker, and the dashed centerline, extended before the runway;
- the **threshold** (`THR` plus the runway designator), the **aiming point** bars (`AIM`, the "captain bars"), the end of the **touchdown zone** (`TDZ`) and the runway **end** (`END`). The airport is named on the left;
- the aircraft's **path** over this runway: dotted while airborne, solid on the ground, with a yellow **✕** at each touchdown (hidden together with the touchdown marker);
- the **aircraft** at the cursor, rotated to its heading, with a white **heading** arrow, a green **ground track** arrow (longer for higher ground speed) and an orange **wind** arrow pointing the way the wind blows (longer for stronger wind). The arrows are drawn at their true angles relative to the runway, so the crab angle and drift look the way they are;
- a label above the aircraft with its distance from the aiming point (`+420 ft AIM` is past the bars, negative is before them), and a line of text with the runway, the distance from the aiming point, the offset from the centerline (`L`/`R`), true heading and track, ground speed, height above ground and the wind with its crosswind (`XW`, from left or right) and headwind/tailwind (`HW`/`TW`) components.

The view always shows **the runway the cursor point is about**. A point counts as being about a runway when it is below 1500 ft above ground, within 45° of the runway heading, and within half a nautical mile of the extended centerline, from 5 NM before the runway up to 2000 ft past its end. With parallel runways, the closest centerline wins. So after a go-around and a landing on another runway, scrubbing across the recording switches the view automatically. Where the cursor is not about any runway, for example a recording started in cruise, the view says **No runway near the cursor**. If the aircraft is beyond the edge of the view, the aircraft is pinned to that edge and the label shows ◀ or ▶.

Across the runway, distances are magnified so that small deviations from the centerline are visible; along the runway the scale is true. **Scroll the mouse wheel** over the view to zoom across the runway, and **right-click** it to reset. **Drag the top edge** of the view to make it taller or shorter. The **Runway** row in the legend shows or hides it.

Runway positions come from the simulator's airport database. The aiming point and touchdown zone are not in that database, so they are placed by the standard chosen in Settings (FAA, ICAO by runway length, or a fixed distance). Distances are measured from the aircraft's reference point (close to its center of gravity), not the main gear.

### The "Data & Scale" legend

The panel in the top-right corner of the graph (see the first screenshot) has one row per plot line:

- a **color swatch** and the line's **short name**. Hover over the row to see the full name;
- the line's **current range**, for example `±20.0°` or `0.0–100.0 ft`. **Scroll the mouse wheel over the range** to zoom that line in (wheel up) or out (wheel down) by 10% per notch. Which end of the range moves depends on the line's *Scroll scaling* setting: both ends, min only, or max only;
- a **checkbox** to show or hide the line.

The **Touchdown** row shows or hides the touchdown marker, and the **Runway** row shows or hides the [runway view](#runway-view).

A row is **dimmed** when its line can't be drawn for the loaded data. For example, the recording doesn't contain that variable, or recorded it in different units. Hover over the dimmed row to see the reason.

**Drag the panel by its title bar** to move it anywhere on the graph. Click **▼ / ▶** to collapse or expand it.

### Adjusting line scales on the graph

Each drawn line has a **colored dot at its starting point**. Hover over the dot to see a short hint.

| Action on the dot | Effect |
|---|---|
| **Left-drag up/down** | Moves the line vertically by shifting its range. |
| **Mouse wheel** | Zooms the line's range around the dot's value, so the dot stays under the mouse. |
| **Right-click** | Resets the line's range to the default from Settings. |

Changes to ranges only affect the current view. They reset to the configured defaults when settings are applied.

### Magnifier

![Magnifier showing the PFD at 2x](docs/screenshots/magnifier.png)

**Right-drag a rectangle** anywhere over the video. When you release the button, the app shows a **live 2× magnified copy** of that area in a yellow frame. It keeps updating while the video plays or you scrub. This is handy for reading the PFD, the speed tape or the runway markings.

- **Left-drag** the magnified frame to move it.
- **Right-click** the frame, or right-click anywhere on the graph without dragging, to remove it.
- Loading another recording or pressing **Clean** also removes it.

### Save, Load and Clean

- **Load** opens a `.json` recording. If a `.mp4` with the same name is in the same folder, the video is opened as well.
- **Save** writes the recording on screen into **its own** `.json` file, the one next to its video. There's no file dialog and no "save as", because a copy elsewhere wouldn't be next to its video any more. Recordings are saved automatically when they stop, so Save is only needed after changing a recording's plot lines (see [A recording's own plot lines](#a-recordings-own-plot-lines)), and it's enabled only then. It's also enabled when a recording's automatic save failed (e.g. a full disk), to try again.
- If the recording on screen has unsaved changes, **Load**, **Clean**, **Start recording** and closing the app first ask whether to save them (Yes / No / Cancel). An **auto-started** recording can't ask in the middle of an approach, so it saves them automatically.
- **Clean** empties the graph and closes the video.

Clean, Save, Load, Plot lines and Settings are disabled while a recording is in progress. When a recording starts, the previous recording's video is closed; the new recording's video opens when it stops.

### Settings

Changes in the Settings dialog apply only when you press **OK**, and are saved to `settings.json`. **Cancel** discards them. **OK** is disabled, and an error is shown in red, while any field is invalid: for example, a formula that doesn't parse, or the same simvar used with two different units.

**Game controllers**

- Lists every attached DirectInput game controller (stick, yoke, throttle, pedals, gamepad…) with the axes the app detected on it, e.g. `T.16000M: X, Y, Z rotation, Slider 1`. Click **Refresh** after plugging a device in while the dialog is open. Two identical devices are told apart as `Name` and `Name (2)`.
- Which devices are recorded is not chosen here. Each joystick-axis variable of a plot line names its own device (see [Plot lines and formulas](#plot-lines-and-formulas)), and every device that some plot line uses is recorded, so you can record a stick, a throttle and pedals at the same time.
- At the start of every recording, the app checks again which of these devices are present, so you can plug one back in at any time. The axes of a device that is missing aren't recorded, and the lines using them aren't drawn for that recording. If a device is unplugged *during* a recording, its values are left empty (a gap in the line) and it's picked up again within about a second of plugging it back in.

**Video**

- **Record video of the MSFS window**: turns video capture on or off. With it off, only data is recorded.
- **MSFS process name**: how the app finds the simulator window. An exact process name match is tried first, then a part of the window title. The default is `Microsoft Flight Simulator`. It matches the title of the simulator's window.

**Auto capture**

- **Start below AGL (ft)**: auto-capture starts when the aircraft descends through this height above ground.
- **Stop after touchdown (s)**: auto-capture stops this many seconds after touchdown.
- **Save recordings to**: the folder where recordings (`.json` and `.mp4`) are saved automatically when they stop. **Load** also opens in this folder. By default it is the program's folder. Use **Browse…** to pick a folder, or clear the field to go back to the default. The folder is created when a recording starts, if it doesn't exist yet.

**Runway situation**

- **Record position, wind and nearby runways**: records the data for the [runway view](#runway-view) on every point, regardless of the plot lines. On by default.
- **Look up airports below AGL (ft)**: while the aircraft is at or below this height (500 ft by default), the app asks the simulator for nearby airports every 30 seconds while moving (not while parked), or sooner after moving a few km, and fetches the runways of any airport within 15 km it hasn't seen yet. Above this height no lookups are made. Lookups also stop once a recording crosses the landing threshold of the runway it is tracking, or on touchdown, and resume only after climbing above this height again (e.g. a go-around), so they don't run during the rollout. When a recording stops while runway data is still arriving, saving waits up to 2 seconds for it.
- **Aiming point**: where the aiming point bars start, measured from the landing threshold. **Auto** uses the ICAO rule by landing distance: 150 m (under 800 m), 250 m (under 1200 m), 300 m (under 2400 m) or 400 m. **FAA** uses 1000 ft. **Fixed distance** uses the **Aiming point distance (ft)** field.
- **Touchdown zone (ft)**: length of the touchdown zone from the threshold, 3000 ft by default. On short runways it is limited to half the landing distance.
- **Show before runway (ft)** / **Show after runway (ft)**: how far before the start and past the end of the runway the view reaches (2000 ft and 1000 ft by default).

The marking, touchdown zone and margin settings only change how the view is drawn, so they apply to old recordings too.

**Plot lines**: the *default* plot lines. They decide what new recordings record, and are copied into each new recording. See the next section.

### Plot lines and formulas

![Settings: a plot line using a joystick axis](docs/screenshots/settings-joystick-line.png)

Everything drawn on the graph, and everything recorded apart from the touchdown flag, is defined by the **plot lines**. The plot lines in Settings are the defaults: what a new recording records and is first displayed with. Each recording then keeps its own copy (see [A recording's own plot lines](#a-recordings-own-plot-lines)). The default set is:

| Line | Source | Formula | Notes |
|---|---|---|---|
| Joystick Y (`JoyY`) | Joystick Y axis, shown in degrees (±25° max) | `-x1` | Pushing forward is positive. Choose its device in Settings first; until then it isn't recorded. |
| Pitch attitude (`Pitch`) | `PLANE PITCH DEGREES`, degrees | `-x1` | SimConnect reports nose-down as positive, so the value is negated: nose-up is positive. |
| Elevator deflection (`Elev`) | `ELEVATOR DEFLECTION`, degrees | `-x1` | Same sign convention as pitch. |
| Height AGL (`AGL`) | `PLANE ALT ABOVE GROUND`, feet | `x1` | |
| Vertical speed (`VS`) | `VELOCITY WORLD Y`, feet/minute | `x1` | |
| G-Force (`G`) | `G FORCE`, GForce | `x1` | |

Use the list on the left to **Add**, **Remove** and reorder (▲ ▼) lines. The order of the list is the order of the legend. For the selected line, you can edit:

- **Name**: the descriptive name, shown as the legend tooltip.
- **Short name**: shown in the legend and in the cursor value labels.
- **Color**: a `#RRGGBB` (or `#AARRGGBB`) value. Or click the swatch to pick from a palette of colors chosen to be easy to read on the dark graph:

  ![Color palette](docs/screenshots/settings-color-palette.png)

- **Variables**: the inputs to the formula, named `x1`, `x2`, … in list order. Each variable has a **Source**:
  - **SimVar**: a SimConnect simulation variable name (e.g. `PLANE PITCH DEGREES`, `GENERAL ENG THROTTLE LEVER POSITION:1`) and its **units** (e.g. `degrees`, `feet`, `feet/minute`, `percent`). See the MSFS SDK documentation for the list of simvars. If you enter a simvar name the simulator doesn't recognize, only that variable is lost (the error is written to `app.log`).
  - **Joystick axis**: first the **device** (any attached game controller, or **(none)** to not record it). A saved device that is currently unplugged is shown as "(not connected)" and stays selected. Then the **axis**: X, Y, Z, X/Y/Z rotation, Slider 1 or Slider 2. Axes that the chosen device doesn't have are listed as "(not on device)" and can't be selected. Axes are always *recorded* as percent of full deflection (−100…100). The display scale can be **Percent**, or **Degrees** with a maximum deflection you set (e.g. ±25°). Because the scale only affects display, changing it also changes how old recordings are shown.

  ![Settings: a plot line using a simvar](docs/screenshots/settings-simvar-line.png)

- **Formula**: how the variables are combined into the plotted value. Supported:
  - operators `+ - * / ^` and parentheses. `^` is power and binds tighter than unary minus, so `-x1^2` means `-(x1^2)`;
  - functions `sqrt abs sin cos tan log log10 log2` (`log` is the natural logarithm; functions need parentheses);
  - constants `pi` and `e`;
  - always use `.` as the decimal separator, e.g. `x1*0.5`, whatever your Windows language settings.

  Examples: `-x1` (invert), `x1-9` (subtract the height of the gear above the ground when parked), `x1/x2`, `sqrt(x1^2+x2^2)`. Points where the result can't be computed (e.g. division by zero, or a missing value) are skipped and leave a gap in the line.
- **Default min / Default max**: the line's initial Y range.
- **Scroll scaling**: which end of the range moves when you scroll over the line's range in the legend: **Min and max**, **Min only** or **Max only**. For example, *Max only* suits height AGL, so that 0 ft stays at the bottom.
- **Decimals** and **Display unit**: how values are formatted in the legend and value labels (e.g. `1` and `°` give `6.3°`).

Each simvar is requested from the simulator only once, even if several lines use it. All lines therefore have to use the same units for a given simvar.

When you load a recording, each line is matched against the recorded variables and their units. Lines whose data isn't in the file are dimmed in the legend rather than drawn incorrectly.

### A recording's own plot lines

**Plot lines** in the main window edits the plot lines stored in the recording on screen. The window has the same editor as Settings, with these differences:

- **Variables can only be picked from what the recording contains.** The list on the left shows the recorded simvars with their units, and each recorded game controller with its recorded axes. A simvar variable is picked from the recorded simvars, instead of typing a name and units. A joystick variable offers only the recorded devices, and only the axes recorded for the chosen device; other axes are marked "(not recorded)". Axes from older recordings that didn't store the device are under **Joystick (device not recorded)**. You can still add variables and lines, from those lists.
- **Everything else can be changed freely**: formulas, names, colors, ranges, scroll scaling, decimals, units, and each axis's Percent/Degrees scale.
- A variable stored in the recording's lines that isn't in the data (for example, a device that was unplugged during the recording) is shown as "(not in recording)". Its line isn't drawn until you pick something that was recorded.
- **Use default plot lines** replaces the lines with the defaults from Settings. **Save as default plot lines** makes these lines the defaults in Settings, for future recordings.
- **OK** applies the lines on screen, and the status shows **Unsaved changes**. Press **Save** in the main window to write them into the recording's `.json` file. Settings are not changed.

### Files next to the executable

| File | Purpose |
|---|---|
| `settings.json` | Your settings. Delete it to go back to the defaults. Any setting missing from the file uses its default value. |
| `flight-*.json`, `flight-*.mp4` | Recordings, unless another folder is set in Settings (see [Output files](#output-files)). |
| `flight-*.json.partial` | Only while recording: the crash-safety copy of the data, deleted when the recording is saved, and recovered on the next start if the app stopped mid-recording. |
| `app.log` | Diagnostic log. It is kept across runs and rotated at 1 MB (`app-1.log` … `app-5.log`, newest has the highest number). Check it if video or a simvar doesn't record. |

---

## Known limitations

- **Resizing the simulator window during a recording**, or switching to or from fullscreen, freezes the video for the rest of that recording. The next recording works normally.
- **Go-around without touchdown:** auto-capture stops only after a touchdown. If you go around after an auto-started approach, recording continues until the next touchdown, or until you stop it manually. The same happens if you reset a flight from the air onto the runway.
- **Very long recordings** are saved in one go when they stop, which can briefly freeze the window; the longer the recording, the longer the pause.

## Project layout

| Path | Contents |
|---|---|
| `LandingRecorder.csproj` | The WPF application (.NET 8, `net8.0-windows10.0.19041.0`). |
| `WindowVideoCapture/` | Class library for window capture (Windows.Graphics.Capture + Direct3D 11), H.264/AAC encoding (Media Foundation), process-loopback audio capture, and the logger. Does not use SimConnect. |
| `VideoCaptureManualTest/` | Console harness that records a test window to check the capture/encoding pipeline. |
| `LandingRecorder.Tests/` | xUnit tests for the formula engine, settings and recording models, runway geometry, and log rotation. |
| `docs/screenshots/` | Images used in this README. |

See [CLAUDE.md](CLAUDE.md) for a detailed description of the architecture.

## License

The source code is released under the [MIT License](LICENSE).

Third-party components keep their own licenses. They are not part of this repository; NuGet or the MSFS SDK supplies them at build time:

| Component | License |
|---|---|
| SharpDX (DirectInput, Direct3D 11, DXGI, Media Foundation) | MIT |
| System.Drawing.Common, WinRT.Runtime (C#/WinRT) | MIT |
| Microsoft.Windows.SDK.NET (Windows SDK projection, from the .NET SDK targeting pack) | Microsoft Windows SDK license terms |
| SimConnect (`Microsoft.FlightSimulator.SimConnect.dll`, `SimConnect.dll`) | Microsoft Flight Simulator SDK license terms |
| xUnit (tests only) | Apache 2.0 |

Microsoft Flight Simulator is a trademark of Microsoft Corporation. This project is not affiliated with or endorsed by Microsoft. The screenshots show in-game footage, used under Microsoft's Game Content Usage Rules.
