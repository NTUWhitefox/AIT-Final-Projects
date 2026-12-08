using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    [Serializable]
    public sealed class DistrictTrafficJunction
    {
        public string id, label;
        public List<string> nodes = new();
        public List<DistrictJunctionMovement> movements = new();
        public List<DistrictPriorityStop> priorityStops = new();
        public string Anchor => nodes.Count == 0 ? null : nodes[0];
        public string Label => string.IsNullOrWhiteSpace(label) ? id : label;
    }

    [Serializable]
    public sealed class DistrictPriorityStop
    {
        public string entry, stopLine;
    }

    [Serializable]
    public sealed class DistrictJunctionMovement
    {
        public string id, entry, exit;
        public int entryLane = 1, exitLane = 1;
        public float width = 1.8f;
        public List<Vector2> waypoints = new();
    }
}
