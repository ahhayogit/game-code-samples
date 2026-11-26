using System.Collections.Generic;
using System.Text;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEngine;

namespace BoneJoursTale.Presentation.Dev
{
    /// <summary>
    /// Development tool: measures where a frame's time goes, in play, without the recorder. It plays a few variants one
    /// after another (as built; point-light shadows off; the camera's MSAA off; both), each for a few seconds after a
    /// warm-up, and logs per variant: frame, main-thread CPU and GPU time (mean and 95th percentile, from
    /// FrameTimingManager), the main thread's parts (the player loop's phases, the editor's own loop), the renderer's
    /// counters (SetPass calls, triangles, shadow casters) and the managed allocations per frame. V-sync is off while it
    /// measures (a 60 Hz cap hid the CPU's own time). Every change is put back when it ends. Add it to any object in
    /// play: it starts by itself. <see cref="Only"/> = one variant (0 = as built) measured for <see cref="Measure"/> s.
    /// </summary>
    public sealed class PerfProbe : MonoBehaviour
    {
        public float Warmup = 1.5f, Measure = 4f;
        public int Only = -1;

        private static readonly string[] Variants = { "as built", "point shadows off", "MSAA off", "both off" };

        // The main thread's parts, by profiler marker name (whatever category each is filed under).
        private static readonly (string Label, string Marker)[] Parts =
        {
            ("player loop", "PlayerLoop"), ("editor loop", "EditorLoop"),
            ("scripts Update", "Update.ScriptRunBehaviourUpdate"), ("scripts LateUpdate", "PreLateUpdate.ScriptRunBehaviourLateUpdate"),
            ("awaitables", "Update.ScriptRunDelayedTasks"), ("animation", "PreLateUpdate.DirectorUpdateAnimationBegin"),
            ("animation end", "PreLateUpdate.DirectorUpdateAnimationEnd"), ("physics", "FixedUpdate.PhysicsFixedUpdate"),
            ("fixed scripts", "FixedUpdate.ScriptRunBehaviourFixedUpdate"), ("renderers", "PostLateUpdate.UpdateAllRenderers"),
            ("skinning", "PostLateUpdate.UpdateAllSkinnedMeshes"), ("render", "PostLateUpdate.FinishFrameRendering"),
            ("wait for GPU", "Gfx.WaitForPresentOnGfxThread"), ("GC", "GC.Collect"),
        };

        private ProfilerRecorder _setPass, _triangles, _casters, _gc;
        private readonly List<ProfilerRecorder> _parts = new();
        private readonly List<string> _partLabels = new();
        private double[] _partSums = new double[0];
        private readonly List<Light> _shadowed = new();
        private readonly List<LightShadows> _shadows = new();
        private Camera _camera;
        private bool _msaa, _wasInBackground;
        private int _vSync;
        private int _variant = -1;
        private float _until;
        private bool _measuring;
        private readonly List<double> _frame = new(), _cpu = new(), _gpu = new();
        private double _setPassSum, _triSum, _casterSum, _gcSum;
        private readonly StringBuilder _report = new();
        private readonly FrameTiming[] _timing = new FrameTiming[1];

        private void OnEnable()
        {
            // The editor is usually unfocused while this runs: without this, play stops ticking.
            _wasInBackground = Application.runInBackground;
            Application.runInBackground = true;
            _vSync = QualitySettings.vSyncCount;
            QualitySettings.vSyncCount = 0;
            _setPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            _triangles = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count");
            _casters = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Shadow Casters Count");
            _gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            var handles = new List<ProfilerRecorderHandle>();
            ProfilerRecorderHandle.GetAvailable(handles);
            foreach ((string label, string marker) in Parts)
            {
                foreach (ProfilerRecorderHandle h in handles)
                {
                    if (ProfilerRecorderHandle.GetDescription(h).Name != marker) continue;
                    _parts.Add(new ProfilerRecorder(h, 1, ProfilerRecorderOptions.Default));
                    _partLabels.Add(label);
                    break;
                }
            }
            foreach (ProfilerRecorder r in _parts) r.Start();
            _partSums = new double[_parts.Count];
            _camera = Camera.main;
            _msaa = _camera != null && _camera.allowMSAA;
            foreach (Light l in FindObjectsByType<Light>(FindObjectsSortMode.None))
            {
                if (l.type == LightType.Directional || l.shadows == LightShadows.None) continue;
                _shadowed.Add(l);
                _shadows.Add(l.shadows);
            }
            _report.Append($"Perf probe: {_shadowed.Count} shadowed lights, {Screen.width}x{Screen.height}, MSAA {(_msaa ? QualitySettings.antiAliasing.ToString() : "off")}, v-sync off while measuring");
            if (Only >= 0) _variant = Only - 1;
            Next();
        }

        private void OnDisable()
        {
            Apply(0);
            Application.runInBackground = _wasInBackground;
            QualitySettings.vSyncCount = _vSync;
            _setPass.Dispose();
            _triangles.Dispose();
            _casters.Dispose();
            _gc.Dispose();
            foreach (ProfilerRecorder r in _parts) r.Dispose();
            _parts.Clear();
        }

        private void Next()
        {
            _variant++;
            if (_variant >= Variants.Length || Only >= 0 && _variant > Only)
            {
                Apply(0);
                Debug.Log(_report.ToString(), this);
                enabled = false;
                return;
            }
            Apply(_variant);
            _measuring = false;
            _until = Time.realtimeSinceStartup + Warmup;
            _frame.Clear();
            _cpu.Clear();
            _gpu.Clear();
            _setPassSum = _triSum = _casterSum = _gcSum = 0;
            System.Array.Clear(_partSums, 0, _partSums.Length);
        }

        private void Apply(int variant)
        {
            bool shadowsOff = variant == 1 || variant == 3, msaaOff = variant == 2 || variant == 3;
            for (int i = 0; i < _shadowed.Count; i++)
            {
                if (_shadowed[i] != null) _shadowed[i].shadows = shadowsOff ? LightShadows.None : _shadows[i];
            }
            if (_camera != null) _camera.allowMSAA = _msaa && !msaaOff;
        }

        private void Update()
        {
            FrameTimingManager.CaptureFrameTimings();
            if (!_measuring)
            {
                if (Time.realtimeSinceStartup < _until) return;
                _measuring = true;
                _until = Time.realtimeSinceStartup + Measure;
                return;
            }
            _frame.Add(Time.unscaledDeltaTime * 1000.0);
            if (FrameTimingManager.GetLatestTimings(1, _timing) > 0)
            {
                _cpu.Add(_timing[0].cpuMainThreadFrameTime);
                _gpu.Add(_timing[0].gpuFrameTime);
            }
            _setPassSum += _setPass.LastValue;
            _triSum += _triangles.LastValue;
            _casterSum += _casters.LastValue;
            _gcSum += _gc.LastValue;
            for (int i = 0; i < _parts.Count; i++) _partSums[i] += _parts[i].LastValue * 1e-6; // ns -> ms
            if (Time.realtimeSinceStartup < _until) return;
            int n = Mathf.Max(1, _frame.Count);
            _report.Append(System.FormattableString.Invariant(
                $"\n  {Variants[_variant],-18} frame {Mean(_frame):0.0} ms (p95 {P95(_frame):0.0}, worst {Max(_frame):0.0}) | CPU main {Mean(_cpu):0.0} | GPU {Mean(_gpu):0.0} (p95 {P95(_gpu):0.0}) | SetPass {_setPassSum / n:0} | tris {_triSum / n / 1000.0:0}k | shadow casters {_casterSum / n:0} | GC {_gcSum / n / 1024.0:0.0} KB/frame | {n} frames"));
            _report.Append("\n    main thread ms/frame:");
            for (int i = 0; i < _parts.Count; i++) _report.Append(System.FormattableString.Invariant($" {_partLabels[i]} {_partSums[i] / n:0.00} |"));
            Next();
        }

        private static double Mean(List<double> v)
        {
            if (v.Count == 0) return double.NaN;
            double s = 0;
            foreach (double x in v) s += x;
            return s / v.Count;
        }

        private static double Max(List<double> v)
        {
            double m = double.NaN;
            foreach (double x in v) m = double.IsNaN(m) || x > m ? x : m;
            return m;
        }

        private static double P95(List<double> v)
        {
            if (v.Count == 0) return double.NaN;
            var sorted = new List<double>(v);
            sorted.Sort();
            return sorted[Mathf.Min(sorted.Count - 1, (int)(sorted.Count * 0.95))];
        }
    }
}
