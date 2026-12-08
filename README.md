# WLED plugin for HomeSeer 4 (v0.3.0)

Controls WLED LED controllers from HomeSeer 4: on/off, brightness, segments, and
segment layouts stored as presets in HomeSeer. Changes made elsewhere (WLED app,
Node-RED, buttons, other integrations) show up in HomeSeer right away.

## Install

The zip mirrors the HomeSeer 4 folder, so its contents go straight into it:

```
HSPI_WLED.exe            -> HomeSeer folder (next to the other HSPI_*.exe plugins)
HSPI_WLED.exe.config     -> HomeSeer folder
Bin\WLED\*.dll           -> HomeSeer folder\Bin\WLED
html\WLED\wled.html      -> HomeSeer folder\html\WLED
```

1. Find the HomeSeer folder: the one that holds the other plugins' `HSPI_*.exe` files and the
   `Bin`, `Data` and `html` folders (on Windows usually `C:\Program Files (x86)\HomeSeer HS4`).
2. Unzip and copy everything inside `WLED-HS4-<version>` into that folder, merging folders.
3. In HomeSeer go to Plugins > Manage. If WLED isn't listed, restart HomeSeer once.
   Enable **WLED**.
4. Plugins > WLED > **WLED Manager**: add each controller by IP address.

`Data\WLED\wled.json` (controllers and HomeSeer presets) is created by the plugin on first save.
Settings are kept in `Config\WLED.ini` by HomeSeer.

To upgrade: disable the plugin, copy the new files over the old ones, enable it again.

On Linux HS4 the layout is the same; the plugin runs under Mono like other HS4 plugins.

## What you get in HomeSeer

One device per controller, located in "WLED", with these features:

| Feature | Values | Notes |
|---|---|---|
| Light | 0 = Off, 1-100 = brightness %, 255 = On (last level) | Off/On buttons and a dim slider. |
| Segment N - name | same as Light | One per WLED segment, created automatically as segments appear. A removed segment's feature shows "Not present" and is kept so events using it don't break. |
| Segment N - name Effect | effect id | Drop-down of the effects read from the controller. |
| Segment N - name Speed / Intensity | 0-255 | Effect speed and intensity sliders. |
| Segment N - name Color | color picker | Primary color of the segment. |
| Timed Light | 0 = Off, 1 = running | Start / Off buttons. While running the status shows the time left. |
| Timed Light Duration | 1-255 minutes | |
| Timed Light Mode | 0 Instant, 1 Fade, 2 Color fade, 3 Sunrise | |
| Timed Light Target Brightness | 0-100 % | Brightness at the end of the timer; 0 ends with the light off. |
| Sensor name | number (or text) | One per reading from WLED usermods (temperature, PIR, light, etc.), created when the controller first reports it. |
| WLED Preset | 0 = None, else preset ID | Lists the presets stored on the controller and shows which is active. Select one to load it. |
| HomeSeer Preset | 0 = None, else HomeSeer preset number | Lists the HomeSeer presets for this controller. Select one to apply it. |
| Connection | 0 = Offline, 1 = Online | |

All of these work in HomeSeer events like any other device.

## WLED Manager page

- **Controllers**: add by IP, rename, change address, default WLED preset ID.
- **Segments**: one card per segment with name, start/stop, grouping, spacing, offset,
  On / Reverse direction / Mirror checkboxes, brightness, effect, speed, intensity, palette
  and the three segment colors. Add and delete segments.
- **Timed Light**: duration, mode and target brightness, with Start and Stop.
- **Sensors**: current readings from the controller's usermods.
- **HomeSeer presets**: see below. Presets capture effects, colors, palettes, speed and
  intensity along with the segment layout.

## HomeSeer presets and WLED preset IDs

In WLED Manager, **Save preset** captures the controller's current segments (bounds,
names, colors, effects, on/off and brightness per segment) and stores them in HomeSeer
(`Data\WLED\wled.json`).

**Apply** (or selecting it on the HomeSeer Preset feature, including from events) sends
the layout to the controller and saves it into a WLED preset ID set in HomeSeer, replacing
whatever that ID held. The controller then reports that preset ID as active, so the WLED
app and Node-RED see it too. Segments that aren't in the preset are removed.

Which WLED preset ID is used:
1. The preset's own **WLED preset ID** (1-250), if set.
2. Otherwise the controller's **Default WLED preset ID** (Controllers table). Set it to 1
   and every HomeSeer preset you apply lands in WLED preset 1.
3. If neither is set, the layout is only sent and nothing is saved on the controller.

Because applies reuse the same ID, the controller's preset storage never grows. Each apply
with an ID does rewrite WLED's presets.json on flash.

Other buttons:
- **Save to WLED** stores the preset in its ID without leaving it on the lights: with the
  setting "restore what the lights showed before" on (the default), the previous look is put back.
- **Auto-save to WLED** does that every time the preset is saved or re-captured.
- **Re-capture** replaces the stored segments with what the controller shows now.

Turning on a Segment feature while the whole strip is off also turns the strip on.

## Live updates

The plugin keeps a WebSocket open to each controller (`ws://<ip>/ws`). WLED pushes its
state on every change, whatever made it, and HomeSeer updates within a fraction of a second.
If the WebSocket can't be opened it polls `/json/si` (interval in plugin settings, default
10 s) and keeps retrying the WebSocket. WLED allows only a few WebSocket clients at once
(usually 4), counting open browser tabs of the WLED UI.

## Settings (Plugins > WLED > Settings)

- Polling interval (only used without a WebSocket)
- Restore the previous look after saving to a WLED slot
- Debug logging

## Build

```
dotnet build src/HSPI_WLED -c Release      # targets .NET Framework 4.6.2, builds on Windows or Linux
dotnet run --project tests/WledSim         # 51 checks against a simulated WLED controller
```
