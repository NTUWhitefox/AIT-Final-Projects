using System;
using UnityEngine;

namespace AIT.Riding.Authoring
{
    public sealed class DistrictUnsignalizedJunction : MonoBehaviour
    {
        public string junctionId;
        // A bound stop line identifies a yielding approach. The other approaches have priority.
        public DistrictSignalController.Approach[] approaches = Array.Empty<DistrictSignalController.Approach>();
        public DistrictSignalController.Movement[] movements = Array.Empty<DistrictSignalController.Movement>();
    }
}
