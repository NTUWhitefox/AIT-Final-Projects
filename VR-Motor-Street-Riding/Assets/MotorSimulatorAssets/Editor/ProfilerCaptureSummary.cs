using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;

namespace AIT.Riding.ProfilingTools
{
    // Loads a saved Profiler capture (.data) and writes a plain-text summary of
    // main-thread time per marker, so hotspots can be read without the Profiler UI.
    // Averages are reported over all frames and over the slowest half (the riding frames).
    static class ProfilerCaptureSummary
    {
        const int MaxPathDepth = 9;

        sealed class Stat { public double total, self, calls; }

        [MenuItem("AIT/Profiler/Summarize Latest Capture")]
        static void SummarizeLatest()
        {
            string folder = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "ProfilerCaptures"));
            var latest = Directory.Exists(folder)
                ? new DirectoryInfo(folder).GetFiles("*.data").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault() : null;
            string path = latest?.FullName ?? EditorUtility.OpenFilePanel("Profiler capture", folder, "data");
            if (!string.IsNullOrEmpty(path)) Summarize(path);
        }

        static void Summarize(string path)
        {
            if (EditorApplication.isPlaying) { Debug.LogWarning("Stop Play mode before summarizing a capture."); return; }
            if (!ProfilerDriver.LoadProfile(path, false)) { Debug.LogError("Could not load " + path); return; }
            int first = ProfilerDriver.firstFrameIndex, last = ProfilerDriver.lastFrameIndex;
            var frames = new List<(int index, float ms)>();
            try
            {
                for (int i = first; i <= last; i++)
                    using (var view = ProfilerDriver.GetHierarchyFrameDataView(i, 0, HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName,
                               HierarchyFrameDataView.columnTotalTime, false))
                        if (view.valid) frames.Add((i, view.frameTimeMs));
                var slow = new HashSet<int>(frames.OrderByDescending(f => f.ms).Take(Math.Max(1, frames.Count / 2)).Select(f => f.index));

                var allPaths = new Dictionary<string, Stat>(); var slowPaths = new Dictionary<string, Stat>();
                var allSelf = new Dictionary<string, Stat>(); var slowSelf = new Dictionary<string, Stat>();
                var children = new List<int>();
                for (int n = 0; n < frames.Count; n++)
                {
                    int frame = frames[n].index;
                    if (n % 25 == 0 && EditorUtility.DisplayCancelableProgressBar("Summarizing capture", $"Frame {n + 1}/{frames.Count}", n / (float)frames.Count))
                        return;
                    bool isSlow = slow.Contains(frame);
                    using var view = ProfilerDriver.GetHierarchyFrameDataView(frame, 0, HierarchyFrameDataView.ViewModes.MergeSamplesWithTheSameName,
                        HierarchyFrameDataView.columnTotalTime, false);
                    if (!view.valid) continue;
                    void Walk(int id, string parent, int depth)
                    {
                        view.GetItemChildren(id, children);
                        var ids = children.ToArray();
                        foreach (int child in ids)
                        {
                            string name = view.GetItemName(child);
                            double total = view.GetItemColumnDataAsFloat(child, HierarchyFrameDataView.columnTotalTime);
                            double self = view.GetItemColumnDataAsFloat(child, HierarchyFrameDataView.columnSelfTime);
                            double calls = view.GetItemColumnDataAsFloat(child, HierarchyFrameDataView.columnCalls);
                            string key = parent.Length == 0 ? name : parent + " > " + name;
                            Add(allSelf, name, total, self, calls);
                            if (isSlow) Add(slowSelf, name, total, self, calls);
                            if (depth < MaxPathDepth)
                            {
                                Add(allPaths, key, total, self, calls);
                                if (isSlow) Add(slowPaths, key, total, self, calls);
                            }
                            if (total > .01) Walk(child, key, depth + 1);
                        }
                    }
                    Walk(view.GetRootItemID(), "", 0);
                }

                var text = new StringBuilder();
                var ms = frames.Select(f => f.ms).OrderBy(v => v).ToArray();
                text.AppendLine($"Capture: {Path.GetFileName(path)}");
                text.AppendLine(Invariant($"Frames {frames.Count}; frame ms median {ms[ms.Length / 2]:F2}, p90 {ms[(int)(ms.Length * .9)]:F2}, slow-half mean {frames.Where(f => slow.Contains(f.index)).Average(f => f.ms):F2}"));
                Section(text, "SELF time by marker, slowest half (ms per frame)", slowSelf, slow.Count, s => s.self, 60);
                Section(text, "TOTAL time by call path, slowest half (ms per frame, >= 0.15 ms)", slowPaths, slow.Count, s => s.total, 250, .15);
                Section(text, "SELF time by marker, all frames (ms per frame)", allSelf, frames.Count, s => s.self, 40);
                string output = Path.ChangeExtension(path, null) + "_summary.txt";
                File.WriteAllText(output, text.ToString());
                Debug.Log("Profiler summary written to " + output);
                EditorUtility.RevealInFinder(output);
            }
            finally { EditorUtility.ClearProgressBar(); }
        }

        static void Add(Dictionary<string, Stat> map, string key, double total, double self, double calls)
        {
            if (!map.TryGetValue(key, out var stat)) map[key] = stat = new Stat();
            stat.total += total; stat.self += self; stat.calls += calls;
        }

        static void Section(StringBuilder text, string title, Dictionary<string, Stat> map, int frames, Func<Stat, double> by, int limit, double minimum = 0)
        {
            text.AppendLine().AppendLine("== " + title);
            text.AppendLine("  ms/frame   self/frame  calls/frame  name");
            foreach (var pair in map.OrderByDescending(p => by(p.Value)).Take(limit))
            {
                double value = by(pair.Value) / frames;
                if (value < minimum) break;
                text.AppendLine(Invariant($"{pair.Value.total / frames,10:F3} {pair.Value.self / frames,10:F3} {pair.Value.calls / frames,10:F1}  {pair.Key}"));
            }
        }

        static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
