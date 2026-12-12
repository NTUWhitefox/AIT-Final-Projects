using System.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AIT.Riding
{
    // Entry scene of the participant build. Loads the generated ride scene additively and
    // asks the session to run the participant flow (RideStudyUI) instead of opening the
    // developer menu. The ride scene itself is untouched; AIT > Riding > Open District Ride
    // still gives the full menu for tuning.
    [DefaultExecutionOrder(-200)]
    public sealed class RideStudyLauncher : MonoBehaviour
    {
        public string rideScene = "DistrictRide";

        void Awake() => RideLaunchRequest.Study = true;

        IEnumerator Start()
        {
            if (SceneManager.GetSceneByName(rideScene).isLoaded) yield break;
            var load = SceneManager.LoadSceneAsync(rideScene, LoadSceneMode.Additive);
            if (load == null)
            {
                Debug.LogError($"Ride scene '{rideScene}' is not in the build scene list; rebuild the district and add it.");
                yield break;
            }
            yield return load;
            var scene = SceneManager.GetSceneByName(rideScene);
            if (scene.IsValid() && scene.isLoaded) SceneManager.SetActiveScene(scene);
        }
    }
}
