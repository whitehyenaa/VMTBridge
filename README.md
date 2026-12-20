# VMT Bridge

A Beat Saber mod that makes **VMT / PinoVMT** full body trackers work with **Custom Avatars** on Beat Saber's OpenXR builds (tested on 1.40.8).

## The problem

Since Beat Saber moved to OpenXR, Custom Avatars reads trackers through SteamVR's OpenXR runtime. SteamVR only exposes a tracker to OpenXR games if its input profile maps to a Vive tracker. VMT-based drivers such as PinoVMT don't declare one. The trackers show up fine in SteamVR, but the game never sees them, so your avatar's hips and feet don't move.

## What this mod does

VMT Bridge reads tracker poses directly from SteamVR (OpenVR) and feeds them into the game's input system as the Waist / LeftFoot / RightFoot trackers that Custom Avatars already looks for. It doesn't patch Custom Avatars or your tracker driver.

- Uses the tracker roles you already set in SteamVR (**Settings → Controllers → Manage Trackers**).
- Works with any SteamVR tracker that has a Waist, Left Foot or Right Foot role. Real Vive trackers are skipped, because they already work natively.
- Waits until the main menu has loaded before touching SteamVR. This avoids a crash caused by the OpenXR restart at startup.
- If something goes wrong, it logs the error once and turns itself off rather than crashing the game.

## Requirements

- Beat Saber 1.40.x on PC, running through SteamVR (SteamVR must be your OpenXR runtime)
- [BSIPA](https://github.com/nike4613/BeatSaber-IPA-Reloaded) 4.3+
- Custom Avatars 5.x
- OpenXR Tracker Profiles (installed alongside Custom Avatars)
- OpenVR API (installed alongside Custom Avatars)

## Install

1. Download `VMTBridge.dll` from [Releases](../../releases).
2. Put it in your Beat Saber `Plugins` folder.
3. In SteamVR, assign your VMT trackers the **Waist**, **Left Foot** and **Right Foot** roles.
4. Start the game, pick a full body avatar and calibrate.

## Troubleshooting

Check `Logs/_latest.log` for lines from `VMT Bridge`. A healthy start looks like this:

```
[VMT Bridge] Waiting for main menu
[VMT Bridge] Main menu loaded; starting in 3s
[VMT Bridge] OpenVR initialized as overlay
[VMT Bridge] Waist: device 4 (vmt/VMT_7)
[VMT Bridge] LeftFoot: device 5 (vmt/VMT_11)
[VMT Bridge] RightFoot: device 6 (vmt/VMT_12)
[VMT Bridge] Added XRTracker {Waist}
[VMT Bridge] HMD alignment check: OpenVR (x, y, z) vs OpenXR (x, y, z)
```

- **`Waist: no tracker`**: that role isn't assigned in SteamVR's Manage Trackers.
- **The two alignment numbers differ by more than a few cm**: trackers will appear offset. Please open an issue with your log.
- **`Disabled after error`**: please open an issue with your log.

## Building

Requires the .NET SDK and a modded Beat Saber install to reference.

```
dotnet build -c Release -p:GameDir="C:\Path\To\Beat Saber"
```

The output is `bin/Release/VMTBridge.dll`.

## License

MIT
