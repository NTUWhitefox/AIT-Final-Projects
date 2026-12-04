using System;
using System.Collections.Generic;
using AIT.Riding.Authoring;
using UnityEngine;

namespace AIT.Riding.Editor
{
    [Serializable]
    internal sealed class DistrictHistory
    {
        const int Limit = 64;

        [Serializable]
        struct Step
        {
            public string label, state;
        }

        [SerializeField] List<Step> undo = new(), redo = new();
        [SerializeField] string recorded;

        internal string UndoLabel => undo.Count > 0 ? undo[^1].label : null;
        internal string RedoLabel => redo.Count > 0 ? redo[^1].label : null;

        internal void Sync(DistrictDraft draft)
        {
            string state = JsonUtility.ToJson(draft);
            if (recorded != state) { undo.Clear(); redo.Clear(); }
            recorded = state;
        }

        internal void Record(DistrictDraft draft, string before, string label)
        {
            recorded = JsonUtility.ToJson(draft);
            if (recorded == before) return;
            undo.Add(new Step { label = label, state = before });
            if (undo.Count > Limit) undo.RemoveAt(0);
            redo.Clear();
        }

        internal bool Restore(DistrictDraft draft, bool forward)
        {
            var from = forward ? redo : undo;
            var to = forward ? undo : redo;
            if (from.Count == 0) return false;
            var step = from[^1];
            from.RemoveAt(from.Count - 1);
            to.Add(new Step { label = step.label, state = JsonUtility.ToJson(draft) });
            JsonUtility.FromJsonOverwrite(step.state, draft);
            recorded = step.state;
            return true;
        }
    }
}
