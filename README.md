# WLED plugin for HomeSeer 4 (v0.2.0)

Controls WLED LED controllers from HomeSeer 4: on/off, brightness, segments, and
segment layouts stored as presets in HomeSeer. Changes made elsewhere (WLED app,
Node-RED, buttons, other integrations) show up in HomeSeer right away.

## Install

1. Stop nothing; HomeSeer can stay running.
2. Copy into the HomeSeer folder (the one that holds `HSConsole.exe`, e.g. `C:\Program Files (x86)\HomeSeer HS4`):
   - `HSPI_WLED.exe` and `HSPI_WLED.exe.config` into the HomeSeer folder itself
   - the `html\WLED` folder into HomeSeer's `html` folder, so you end up with `html\WLED\wled.html`
3. `PluginSdk.dll`, `HSCF.dll` and `Newtonsoft.Json.dll` are already in the HomeSeer folder.
   The copies in `libs-if-missing\` are only for an install that somehow lacks them; don't overwrite newer ones.
4. In HomeSeer: Plugins > Manage, find **WLED** and enable it.
5. Plugins > WLED > **WLED Manager**: add each controller by IP address.

On Linux HS4, same layout; the plugin runs under Mono like other HS4 plugins.

## What you get in HomeSeer

One device per controller, located in "WLED", with these features:

| Feature | Values | Notes |
|---|---|---|
| Light | 0 = Off, 1-100 = brightness %, 255 = On (last level) | Off/On buttons and a dim slider. |
| Segment N - name | same as Light | One per WLED segment, created automatically as segments appear. A removed segment's feature shows "Not present" and is kept so events using it don't break. |
| WLED Preset | 0 = None, else preset ID | Lists the presets stored on the controller and shows which is active. Select one to load it. |
| HomeSeer Preset | 0 = None, else HomeSeer preset number | Lists the HomeSeer presets for this controller. Select one to apply it. |
| Connection | 0 = Offline, 1 = Online | |

All of these work in HomeSeer events like any other device.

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
dotnet run --project tests/WledSim         # 35 checks against a simulated WLED controller
```
