using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace BeyondAgent.Util
{
    // Scales the gameplay camera's orthographic size by a multiplier.
    //
    // The camera we must zoom is Camera.main — that is what renders the world
    // and what HUDManager.Update mirrors onto the UI camera every frame
    // (UICamera.orthographicSize = Camera.main.orthographicSize). Zooming any
    // other CameraFollow instance has no visible effect: the view stays put
    // and HUDManager keeps the UI pinned to the unchanged main size. So we
    // resolve the CameraFollows whose private cam == Camera.main and, failing
    // that, fall back to zooming Camera.main directly.
    //
    // We keep CameraFollow's private camHalfHeight/Width in sync on every
    // matching follow because the game's LateUpdate uses them to clamp the
    // camera inside the area's BoxCollider confiner — stale half-extents would
    // let the camera drift past the room edge after zooming out. cam,
    // camHalfHeight, and camHalfWidth are all private, so that path is
    // reflection. Field handles resolve once in the static constructor; if a
    // future game version renames them we log once and the confiner sync is
    // skipped (the zoom itself still applies via Camera.main).
    //
    // Logging goes through UnityEngine.Debug, not BeyondLog: this build no
    // longer runs under the standalone launcher, so BeyondLog may be uninitialized.
    public static class CameraZoom
    {
        public const float Min = 0.5f;
        public const float Max = 3.0f;
        public const float Default = 1.0f;

        public static float Multiplier = Default;

        private static readonly FieldInfo _fCam;
        private static readonly FieldInfo _fHalfH;
        private static readonly FieldInfo _fHalfW;
        private static readonly bool _fieldsResolved;

        private static Camera _trackedCam;
        private static float _originalOrthoSize;
        private static float _originalFov;
        private static float _lastSetSize = float.NaN;
        private static float _loggedMult = float.NaN;
        private static float _appliedMult = float.NaN;

        // Every CameraFollow aimed at the main camera, cached: finding them is
        // a whole-scene FindObjectsOfType, and Apply runs every frame while the
        // zoom is off default. All of them get the half-extents, because any
        // one that is running clamps the camera with its own — that way an
        // old follow left running beside its replacement doesn't matter.
        private static readonly List<CameraFollow> _follows = [];
        private static Camera _followCam;     // the camera the last scan was for
        private static int _followsRunning;   // how many of _follows were running then
        private static float _nextFollowScan;

        // A follow can show up after its camera does, or beside one that is
        // still running (area changes), and only a scan finds it. So the
        // cache is trusted for this long at most — still a scan every few
        // frames rather than every frame.
        private const float FollowRescanSeconds = 0.25f;

        static CameraZoom()
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
            _fCam = typeof(CameraFollow).GetField("cam", Flags);
            _fHalfH = typeof(CameraFollow).GetField("camHalfHeight", Flags);
            _fHalfW = typeof(CameraFollow).GetField("camHalfWidth", Flags);

            List<string> missing = [];
            if (_fCam == null)
            {
                missing.Add("cam");
            }

            if (_fHalfH == null)
            {
                missing.Add("camHalfHeight");
            }

            if (_fHalfW == null)
            {
                missing.Add("camHalfWidth");
            }

            _fieldsResolved = missing.Count == 0;
            if (!_fieldsResolved)
            {
                Debug.LogWarning($"[CameraZoom] CameraFollow missing private field(s): {string.Join(", ", missing)}. Confiner sync disabled; zoom still applies to Camera.main.");
            }
        }

        public static void Apply()
        {
            try
            {
                Camera cam = Camera.main;
                if (cam == null)
                {
                    return;
                }

                Multiplier = Mathf.Clamp(Multiplier, Min, Max);

                // Find the CameraFollows aimed at the main camera so we can
                // keep their confiner half-extents in sync. None is fine — we
                // still zoom Camera.main, just without the clamp update.
                // A changed multiplier doesn't wait for the next scan:
                // setting it back to Default is the last Apply before OnUpdate
                // stops calling us, and that call has to restore the extents.
                List<CameraFollow> follows = ResolveFollows(cam, scanNow: Multiplier != _appliedMult);
                _appliedMult = Multiplier;

                if (cam != _trackedCam)
                {
                    _trackedCam = cam;
                    _originalOrthoSize = cam.orthographicSize;
                    _originalFov = cam.fieldOfView;
                    _lastSetSize = float.NaN;
                }

                if (cam.orthographic)
                {
                    // Re-capture the base size whenever the game changed it out
                    // from under us (MapCell.InitAsync, cutscenes): if the
                    // current size no longer matches what we last wrote, treat
                    // it as a fresh game-chosen baseline to scale from.
                    if (float.IsNaN(_lastSetSize) ||
                        !Mathf.Approximately(cam.orthographicSize, _lastSetSize))
                    {
                        _originalOrthoSize = cam.orthographicSize;
                    }
                    float size = _originalOrthoSize * Multiplier;
                    cam.orthographicSize = size;
                    _lastSetSize = size;
                    foreach (CameraFollow follow in follows)
                    {
                        _fHalfH.SetValue(follow, size);
                        _fHalfW.SetValue(follow, size * cam.aspect);
                    }
                }
                else
                {
                    cam.fieldOfView = Mathf.Clamp(_originalFov * Multiplier, 1f, 179f);
                }

                if (!Mathf.Approximately(Multiplier, _loggedMult))
                {
                    _loggedMult = Multiplier;
                    Debug.Log($"[CameraZoom] mult={Multiplier:0.00} cam='{cam.name}' ortho={cam.orthographic} size={_originalOrthoSize:0.00}->{cam.orthographicSize:0.00} follow={(follows.Count > 0 ? follows[0].gameObject.name : "<none>")}{(follows.Count > 1 ? $" (+{follows.Count - 1} more)" : "")}");
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogError($"[CameraZoom] Apply failed: {ex}");
            }
        }

        // Every CameraFollow whose private cam is the main camera, running or
        // not (a disabled one keeps correct extents for when it comes back).
        // Empty when none matches (e.g. CameraFollow lives on a different cam,
        // or fields didn't resolve) — Apply then zooms Camera.main alone.
        // The list is cached; scanNow forces a fresh scan.
        private static List<CameraFollow> ResolveFollows(Camera main, bool scanNow)
        {
            if (!_fieldsResolved)
            {
                _follows.Clear();
                return _follows;
            }

            float now = Time.realtimeSinceStartup;
            if (!scanNow && _followCam == main && now < _nextFollowScan && CachedFollowsUnchanged(main))
            {
                return _follows;
            }

            _follows.Clear();
            _followCam = main;
            _followsRunning = 0;
            _nextFollowScan = now + FollowRescanSeconds;

            // Game's Unity build lacks FindObjectSortMode, so the non-obsolete
            // FindObjectsByType overload won't bind. FindObjectsOfType is the only
            // option here — suppress the deprecation warning for this call.
            // It leaves out follows on inactive GameObjects.
#pragma warning disable CS0618
            CameraFollow[] all = Object.FindObjectsOfType<CameraFollow>();
#pragma warning restore CS0618
            if (all == null)
            {
                return _follows;
            }

            foreach (CameraFollow f in all)
            {
                if ((_fCam.GetValue(f) as Camera) == main)
                {
                    _follows.Add(f);
                    if (f.isActiveAndEnabled)
                    {
                        _followsRunning++;
                    }
                }
            }
            return _follows;
        }

        // The cached follows are still the right set: none destroyed or aimed
        // elsewhere, and none started or stopped running since the scan (an
        // old follow switched off as its replacement takes over). Usually one
        // follow, so this is a couple of property reads a frame. These are
        // Unity null checks (a destroyed object equals null) — they must stay
        // == / !=.
        private static bool CachedFollowsUnchanged(Camera main)
        {
            int running = 0;
            foreach (CameraFollow f in _follows)
            {
                if (f == null || (_fCam.GetValue(f) as Camera) != main)
                {
                    return false;
                }

                if (f.isActiveAndEnabled)
                {
                    running++;
                }
            }
            return running == _followsRunning;
        }

        public static void Reset()
        {
            Multiplier = Default;
            Apply();
        }
    }
}
