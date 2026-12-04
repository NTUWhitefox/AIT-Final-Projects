using System;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public sealed class DistrictSignalController : MonoBehaviour
    {
        [Serializable]
        public sealed class Approach
        {
            public string id, street, stopId, queueId, crosswalkId;
            public bool forward;
            public int lanes;
            public Vector3 stopStart, stopEnd;
            public DistrictSignalGroup group;
            public Renderer[] lamps;
        }

        public string junctionId;
        public RideTestSession session;
        public DistrictSignalTiming phaseA, phaseB;
        public float offset;
        public Approach[] approaches = Array.Empty<Approach>();
        int step;
        float elapsed;
        UnityEngine.Object occupant;
        MaterialPropertyBlock lampProperties;
        int shownStep = -1;

        void OnEnable()
        {
            if (session) session.SessionEvent += SessionEvent;
            ResetCycle();
        }

        void OnDisable()
        {
            if (session) session.SessionEvent -= SessionEvent;
        }

        void SessionEvent(string name, string detail)
        {
            if (name == "stage_reset") ResetCycle();
        }

        void Update()
        {
            if (session && session.Running) Advance(Time.deltaTime);
        }

        public void ResetCycle()
        {
            occupant = null;
            step = 0;
            elapsed = 0;
            shownStep = -1;
            Advance(Mathf.Repeat(offset, phaseA.Duration + phaseB.Duration));
        }

        public void Advance(float seconds)
        {
            while (seconds > 0)
            {
                var timing = step < 3 ? phaseA : phaseB;
                float duration = (step % 3) switch { 0 => timing.Green, 1 => timing.Amber, _ => timing.Clearance };
                float remaining = duration - elapsed;
                if (seconds < remaining)
                {
                    elapsed += seconds;
                    break;
                }
                if (step % 3 == 2 && occupant)
                {
                    elapsed = duration;
                    break;
                }
                seconds -= remaining;
                step = (step + 1) % 6;
                elapsed = 0;
            }
            if (shownStep != step) ApplyLamps();
        }

        public bool TryGetApproach(string id, out Approach approach)
        {
            approach = Array.Find(approaches, value => value.id == id);
            return approach != null;
        }

        public PreviewSignalColour ReadSignal(string approachId) => TryGetApproach(approachId, out var approach)
            ? ReadSignal(approach.group) : PreviewSignalColour.Red;

        PreviewSignalColour ReadSignal(DistrictSignalGroup group)
        {
            if (group != (step < 3 ? DistrictSignalGroup.A : DistrictSignalGroup.B)) return PreviewSignalColour.Red;
            return (step % 3) switch { 0 => PreviewSignalColour.Green, 1 => PreviewSignalColour.Amber, _ => PreviewSignalColour.Red };
        }

        // The first traffic integration can reserve the whole junction until it has movement-level conflict data.
        public bool TryEnter(string approachId, UnityEngine.Object vehicle)
        {
            if (!vehicle) return false;
            if (occupant) return occupant == vehicle;
            if (!TryGetApproach(approachId, out var approach) || string.IsNullOrEmpty(approach.stopId) ||
                ReadSignal(approach.group) != PreviewSignalColour.Green) return false;
            occupant = vehicle;
            return true;
        }

        public void Leave(UnityEngine.Object vehicle)
        {
            if (occupant == vehicle) occupant = null;
        }

        public void ApplyLamps()
        {
            lampProperties ??= new MaterialPropertyBlock();
            foreach (var approach in approaches)
            {
                lampProperties.SetFloat("_Phase", (int)ReadSignal(approach.group));
                foreach (var lamp in approach.lamps)
                    if (lamp) lamp.SetPropertyBlock(lampProperties);
            }
            shownStep = step;
        }
    }
}
