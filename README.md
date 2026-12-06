# TotalMix OSC Controller

This software addresses TotalMix FX's fixed, difficult-to-use MIDI mappings by letting you assign MIDI controls to mixer functions yourself.

A Windows desktop controller for RME TotalMix FX. The active application uses a WPF window host with a Direct2D-rendered interface and communicates with TotalMix over Global OSC. MIDI input and output use Windows MIDI (WinMM).

## Run

Build the application from source, then run `publish\TotalmixOSC.exe`. The publish output is not stored in the source repository. The framework-dependent build requires the **.NET 10 Windows Desktop Runtime**.

The application reads and writes `settings.json` beside the executable. If that file is absent, it tries `%LOCALAPPDATA%\TotalmixOSC\settings.json` and migrates it beside the executable. If neither file exists, it starts with defaults and creates the settings file when settings are saved.

## Build from source

The project and C# source are in `Source`. The active project is `Source\TotalmixOSC.csproj`.

```powershell
dotnet publish Source\TotalmixOSC.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=false -o publish
```

Install the .NET 10 SDK to build. `MainForm.cs`, `MixerBusCanvas.cs`, and `UniformScaleDecorator.cs` are retained legacy files and are explicitly excluded from the active project; the current UI is not a WinForms application. Build output (`bin`, `obj`, and `publish`) and per-user `settings.json` files are intentionally excluded from the repository.

## Connect to TotalMix FX

Enable **Global OSC** in TotalMix FX. For the default page, set the TotalMix remote destination to this computer's IP address and port `9001`. In this application, the page's **TotalMix host / IP** is that destination address, **Send port** is TotalMix's listening port (`7001` by default), and **Receive port** is the local port that receives TotalMix replies (`9001` by default).

Each device page has its own host, send port, receive port, and MIDI mappings. Select a page in the Settings endpoint selector before editing its connection values, then choose **Apply page**. Pages are queried when selected; only the active page's incoming OSC state is applied to the mixer. Device names and channel counts are learned from TotalMix OSC status and channel replies. A tab can be renamed by double-clicking or right-clicking it, or selecting it and pressing F2; press Enter to save or Esc to cancel.

On startup and when a page is selected, the application requests `/sendall`, `/sendmix`, and `/sendstate`. It uses the replies to populate controls and discover which channels respond. Channels with no OSC response are hidden and excluded from mixer actions. A stereo right partner is hidden when TotalMix marks the preceding channel as a stereo pair.

## Mixer behavior

- The three mixer rows are **Hardware Inputs**, **Software Playback**, and **Hardware Outputs**. Their channel strips keep a fixed width; use each row's horizontal scrollbar when channels do not fit.
- Input and Playback faders use `/sendmix` route values when available. The displayed channel value is the highest non-silent responding output mix. During a mouse drag, the app keeps the route snapshot and previous maximum captured at drag start, then applies the requested gain ratio to the snapshot. The result is clamped to `-64.8 dB` and the configured maximum.
- Hardware Output faders use the output channel's `faderlin` state and write `/output/{channel}/faderlin` as a normalized value from `0` to `1`. A received zero is displayed as `−∞ dB`.
- In Settings, **Maximum fader: 0 dB** sets the upper limit to `0 dB`; when off, the upper limit is `+6 dB`.
- Pan is shown as `L100` through `C` to `R100`. Mute and Solo are channel controls. The application accepts TotalMix OSC state updates as well as local mouse input.
- **Receive OSC meters** controls whether incoming `/level/...` meter values are received and drawn.
- During MIDI Learn, click the narrow meter bar to map that channel's OSC level to MIDI output. This is feedback-only: incoming MIDI does not change meter data. The OSC dB value is sent as a 0–127 MIDI value across the displayed `-60…0 dB` meter range; meter feedback requires **Receive OSC meters** and a selected MIDI output device.

## Channel Settings, EQ, and Dynamics

The current Direct2D build draws the `⚙`, `EQ`, and `D` channel buttons, but their parameter editor panels are **not implemented in this build**. They do not currently open settings controls. MIDI Learn can select these buttons, but mappings to them do not change a channel parameter. Use TotalMix FX to edit these settings; the application currently provides mixer faders, pan, mute, and solo, plus the global controls described below.

For clarity, channel parameters use the OSC address form `/{bus}/{channel}/{parameter}`, where `bus` is `input`, `playback`, or `output` and channel numbers start at zero. The parameter scope intended for those three buttons is:

- **⚙ Channel settings — Hardware Inputs:** `gain`, `48v`, `instrument`, `pad`, and `autoset` only on physical mic-preamp inputs; `msproc`, `phase`, `width`, `pfl`, `delay`, `color`, and `stereo` on input strips.
- **⚙ Channel settings — Software Playback:** `playchan`, `msproc`, `phase`, `width`, `pfl`, `delay`, `color`, and `stereo`.
- **⚙ Channel settings — Hardware Outputs:** `reflevel`, `fxreturn`, `crossfeed`, `loopback`, `talkbacksel`, `phase`, `width`, `delay`, `color`, and `stereo`. Talkback and loopback controls are output-only.
- **EQ:** `lowcut/enable`, `lowcut/freq`, `lowcut/slope`, `eq/enable`, and EQ band gain/frequency/Q and supported filter-type parameters. Room EQ parameters are separate under `roomeq/...`.
- **D Dynamics:** `dynamics/enable`, gain, attack, release, compressor threshold/ratio, expander threshold/ratio, and `autolevel/enable`, max gain, headroom, and rise time.

The lists above describe parameter scope, not controls currently available in this build. The prefix is the bus and the channel index is zero-based (for example, `/input/0/gain`). Preamp gain/48 V must not appear on playback or output strips, and output-only routing controls must not appear on input or playback strips.

## MIDI

Open **MIDI Learn**, click the specific mixer control, then move a hardware control or send a MIDI message. Each mapping is for one channel control on the selected page. Supported inputs are Control Change (CC), Note On/Off, and Pitch Bend. Mute and Solo toggle on the button press edge; the release message does not toggle them a second time. **Apply** keeps learned mappings; **Cancel** restores the mappings from before Learn started. Right-click a mapped control while Learn is active to clear its mapping.

Select any combination of MIDI input and output devices in Settings. MIDI output mirrors mapped control values: after startup OSC state has been read, the current values are sent to the selected output for motorized faders and LEDs, then subsequent state changes are sent as well. Output feedback supports CC, Note On/Off, and Pitch Bend.

## Global controls

The right pane contains Reverb and Echo enable controls and parameters, Control Room values, DURec transport, snapshots 1–8, and groups. Control Room numeric values can be edited by right-clicking a value, typing a number, and pressing Enter. The displayed Mono, Dim, Recall, and Talk buttons are not wired in this build. The right pane scrolls vertically when needed.

OSC actions use the selected page's host and send port. Their paths follow the supplied `OSCProtocoll_260721.ods` where applicable. This application requests state with `/sendall`, `/sendmix`, and `/sendstate`; it does not send per-channel `/sendchan/...` requests during normal startup.

## Settings and tray

The Settings page exports the settings JSON. Import replaces device pages and application options, including each page's MIDI mappings; in the current build it leaves the selected global MIDI input/output device lists unchanged. **Start with Windows** registers the current executable in the current user's Startup registry key. **Start minimized** controls the initial window state. **Keep in system tray** keeps a tray icon present, hides the window on close, and restores it on a tray-icon double-click. Right-click the tray icon for Open or Exit.
