using System;
using UnityEngine;

namespace AIT.Riding
{
    [Serializable]
    public sealed class RideCurbMergeSite
    {
        public string id, road;
        public Vector3[] path;
        public Vector3 approach, conflict;
        public float parkedYaw, laneEntry;

        NavigationLine line;
        internal float Station;
        internal bool Joined;
        internal float Length => Line.Length;
        NavigationLine Line => line ??= new NavigationLine(path);

        internal void Reset() { Station = 0; Joined = false; }

        internal void Pose(float station, out Vector3 point, out Quaternion rotation)
        {
            station = Mathf.Clamp(station, 0, Line.Length);
            point = Line.At(station);
            Vector3 distance = Line.At(station + .18f) - Line.At(station - .18f);
            rotation = Quaternion.LookRotation(distance.normalized);
        }
    }
}
