using System;
using System.Text;
using IPA;
using OpenXRTrackerProfiles.Features;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.XR;
using UnityEngine.SceneManagement;
using Valve.VR;
using IPALogger = IPA.Logging.Logger;

namespace VMTBridge
{
    /// <summary>
    /// SteamVR's OpenXR runtime only exposes trackers whose input profile maps to a Vive tracker.
    /// Virtual trackers such as VMT / PinoVMT declare no such profile, so OpenXR games never see them.
    /// This plugin reads those trackers straight from OpenVR and publishes them as Unity Input System
    /// XRTracker devices with the usages Custom Avatars binds to: &lt;XRTracker&gt;{Waist|LeftFoot|RightFoot}.
    /// </summary>
    [Plugin(RuntimeOptions.SingleStartInit)]
    public class Plugin
    {
        private static readonly string[] Roles = { "TrackerRole_Waist", "TrackerRole_LeftFoot", "TrackerRole_RightFoot" };
        private static readonly string[] Usages = { "Waist", "LeftFoot", "RightFoot" };

        private const uint None = uint.MaxValue;
        private const float RescanSeconds = 2f;
        private const float StartDelaySeconds = 3f;
        private const float InitRetrySeconds = 10f;
        private const int TrackingStatePositionAndRotation = 3;

        private readonly IPALogger _log;
        private readonly XRTracker[] _devices = new XRTracker[Usages.Length];
        private readonly uint[] _indices = { None, None, None };
        private readonly TrackedDevicePose_t[] _poses = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        private readonly StringBuilder _sb = new StringBuilder(256);

        private float _readyAt = float.MaxValue;
        private float _nextScan;
        private float _nextInit;
        private bool _initialized;
        private bool _paused;
        private bool _loggedAlignment;

        [Init]
        public Plugin(IPALogger logger) => _log = logger;

        [OnStart]
        public void OnStart()
        {
            InputSystem.onBeforeUpdate += OnBeforeUpdate;
            SceneManager.sceneLoaded += OnSceneLoaded; // MainMenu loads additively, so not activeSceneChanged
            _log.Info("Waiting for main menu");
        }

        [OnExit]
        public void OnExit()
        {
            InputSystem.onBeforeUpdate -= OnBeforeUpdate;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            foreach (var d in _devices)
                if (d != null && d.added) InputSystem.RemoveDevice(d);
        }

        // OpenXR Feature Manager restarts the OpenXR session during startup. That tears down the
        // in-process SteamVR client and wipes input devices, and touching OpenVR before it finishes
        // crashes natively. So do nothing until the main menu exists (Custom Avatars' timing too).
        private void OnSceneLoaded(Scene scene, LoadSceneMode _)
        {
            if (scene.name != "MainMenu" || _readyAt != float.MaxValue) return;
            _readyAt = Time.realtimeSinceStartup + StartDelaySeconds;
            _log.Info($"Main menu loaded; starting in {StartDelaySeconds}s");
        }

        private void OnBeforeUpdate()
        {
            try
            {
                UpdateTrackers();
            }
            catch (Exception e)
            {
                // Never take the game down: log once and switch the bridge off.
                InputSystem.onBeforeUpdate -= OnBeforeUpdate;
                _log.Error("Disabled after error: " + e);
            }
        }

        private void UpdateTrackers()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _readyAt) return;

            // If the XR session drops, our OpenVR handle dies with it: stop calling into it,
            // report the trackers as lost, and re-init once the headset is tracked again.
            var hmd = InputSystem.GetDevice<XRHMD>();
            if (hmd == null || hmd.isTracked.ReadValue() < 0.5f)
            {
                Pause();
                return;
            }

            var system = GetSystem(now);
            if (system == null) return;
            _paused = false;

            if (now >= _nextScan)
            {
                Rescan(system);
                _nextScan = now + RescanSeconds;
            }

            EnsureDevices();

            // Zero prediction: virtual trackers usually report no velocity, so OpenVR couldn't extrapolate anyway.
            system.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0f, _poses);

            for (int i = 0; i < _devices.Length; i++)
            {
                uint idx = _indices[i];
                bool ok = idx != None && _poses[idx].bDeviceIsConnected && _poses[idx].bPoseIsValid;
                if (ok)
                {
                    ToUnity(_poses[idx].mDeviceToAbsoluteTracking, out var pos, out var rot);
                    QueueState(_devices[i], true, pos, rot);
                }
                else
                {
                    QueueState(_devices[i], false, default, default);
                }
            }

            if (!_loggedAlignment && _poses[OpenVR.k_unTrackedDeviceIndex_Hmd].bPoseIsValid) LogAlignment(hmd);
        }

        private void Pause()
        {
            if (_paused) return;
            _paused = true;
            if (_initialized) _log.Info("XR session not tracking; pausing");
            _initialized = false;
            foreach (var d in _devices)
                if (d != null && d.added) QueueState(d, false, default, default);
        }

        // Never trust OpenVR.System before calling Init: the OpenXR runtime has already loaded vrclient
        // in-process, so the getter hands back an interface this app never initialized, and calling into
        // it crashes natively. Init as Overlay, like Custom Avatars' OpenVRHelper.
        private CVRSystem GetSystem(float now)
        {
            if (_initialized) return OpenVR.System;
            if (now < _nextInit) return null;

            var err = EVRInitError.None;
            OpenVR.Init(ref err, EVRApplicationType.VRApplication_Overlay);
            if (err != EVRInitError.None)
            {
                _log.Warn($"OpenVR init failed: {err} (retrying in {InitRetrySeconds}s)");
                _nextInit = now + InitRetrySeconds;
                return null;
            }

            _initialized = true;
            _nextScan = 0f; // device indices may have changed while we were away
            _log.Info("OpenVR initialized as overlay");
            return OpenVR.System;
        }

        private void EnsureDevices()
        {
            for (int i = 0; i < _devices.Length; i++)
            {
                if (_devices[i] != null && _devices[i].added) continue;
                _devices[i] = InputSystem.AddDevice<XRTracker>("VMTBridge " + Usages[i]);
                InputSystem.SetDeviceUsage(_devices[i], Usages[i]);
                _log.Info($"Added XRTracker {{{Usages[i]}}}");
            }
        }

        // A full state event is used because isTracked is a bitfield control, which InputState.Change rejects.
        private static void QueueState(XRTracker device, bool tracked, Vector3 pos, Quaternion rot)
        {
            using (StateEvent.From(device, out var ev))
            {
                if (tracked)
                {
                    device.devicePosition.WriteValueIntoEvent(pos, ev);
                    device.deviceRotation.WriteValueIntoEvent(rot, ev);
                }
                device.isTracked.WriteValueIntoEvent(tracked ? 1f : 0f, ev);
                device.trackingState.WriteValueIntoEvent(tracked ? TrackingStatePositionAndRotation : 0, ev);
                InputSystem.QueueEvent(ev);
            }
        }

        // One pass over all devices: map each wanted SteamVR tracker role to a device index.
        private void Rescan(CVRSystem system)
        {
            var found = new[] { None, None, None };
            for (uint idx = 1; idx < OpenVR.k_unMaxTrackedDeviceCount; idx++)
            {
                if (!system.IsTrackedDeviceConnected(idx)) continue;

                // Real Vive trackers already reach OpenXR natively; bridging them too would duplicate them.
                if (GetProp(system, idx, ETrackedDeviceProperty.Prop_ControllerType_String).StartsWith("vive_tracker", StringComparison.Ordinal)) continue;

                string devType = GetProp(system, idx, ETrackedDeviceProperty.Prop_RegisteredDeviceType_String);
                if (devType.Length == 0) continue;

                int slot = Array.IndexOf(Roles, GetRole(devType));
                if (slot >= 0 && found[slot] == None) found[slot] = idx;
            }

            for (int i = 0; i < found.Length; i++)
            {
                if (found[i] == _indices[i]) continue;
                _indices[i] = found[i];
                _log.Info(found[i] == None
                    ? $"{Usages[i]}: no tracker"
                    : $"{Usages[i]}: device {found[i]} ({GetProp(system, found[i], ETrackedDeviceProperty.Prop_RegisteredDeviceType_String)})");
            }
        }

        // Roles live in steamvr.vrsettings, e.g. "trackers": { "/devices/vmt/VMT_7": "TrackerRole_Waist" }.
        private string GetRole(string registeredDeviceType)
        {
            var err = EVRSettingsError.None;
            _sb.Clear();
            OpenVR.Settings.GetString("trackers", "/devices/" + registeredDeviceType, _sb, (uint)_sb.Capacity, ref err);
            return err == EVRSettingsError.None ? _sb.ToString() : "";
        }

        private string GetProp(CVRSystem system, uint idx, ETrackedDeviceProperty prop)
        {
            var err = ETrackedPropertyError.TrackedProp_Success;
            _sb.Clear();
            system.GetStringTrackedDeviceProperty(idx, prop, _sb, (uint)_sb.Capacity, ref err);
            return err == ETrackedPropertyError.TrackedProp_Success ? _sb.ToString() : "";
        }

        // OpenVR is right-handed, Unity left-handed: flip Z (same as SteamVR_Utils.RigidTransform).
        private static void ToUnity(HmdMatrix34_t m, out Vector3 pos, out Quaternion rot)
        {
            pos = new Vector3(m.m3, m.m7, -m.m11);
            rot = Quaternion.LookRotation(new Vector3(-m.m2, -m.m6, m.m10), new Vector3(m.m1, m.m5, -m.m9));
        }

        // One-time diagnostic: OpenVR standing space should match the OpenXR stage space the game renders in.
        private void LogAlignment(XRHMD hmd)
        {
            ToUnity(_poses[OpenVR.k_unTrackedDeviceIndex_Hmd].mDeviceToAbsoluteTracking, out var ovr, out _);
            _log.Info($"HMD alignment check: OpenVR {ovr:F3} vs OpenXR {hmd.devicePosition.ReadValue():F3}");
            _loggedAlignment = true;
        }
    }
}
