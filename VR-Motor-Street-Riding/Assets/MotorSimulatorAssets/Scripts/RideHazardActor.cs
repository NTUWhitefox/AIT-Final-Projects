using UnityEngine;

namespace AIT.Riding
{
    public sealed class RideHazardActor : MonoBehaviour
    {
        public Collider body;
        public Animation animationPlayer;
        public AnimationClip idle, stride;
        public Transform[] wheels;
        public float wheelRadius;
        public Renderer[] turnLamps;
        Quaternion[] wheelRest;
        MaterialPropertyBlock lampBlock;
        float wheelAngle;

        void Awake()
        {
            wheelRest = new Quaternion[wheels.Length];
            for (int i = 0; i < wheels.Length; i++) wheelRest[i] = wheels[i].localRotation;
            lampBlock = new MaterialPropertyBlock();
        }

        public void Place(Vector3 point, Quaternion rotation, float distance, bool signal = false)
        {
            transform.SetPositionAndRotation(point, rotation);
            if (distance == 0) wheelAngle = 0;
            else if (wheelRadius > .01f)
                wheelAngle = Mathf.Repeat(wheelAngle + distance / wheelRadius * Mathf.Rad2Deg, 360);
            if (wheelRest != null)
                for (int i = 0; i < wheels.Length; i++)
                    wheels[i].localRotation = wheelRest[i] * Quaternion.Euler(wheelAngle, 0, 0);
            if (animationPlayer && isActiveAndEnabled)
            {
                var clip = distance > 0 ? stride : idle;
                if (!animationPlayer.IsPlaying(clip.name)) animationPlayer.CrossFade(clip.name, .07f);
                animationPlayer[clip.name].speed = distance > 0
                    ? Mathf.Clamp(distance / (1.32f * Time.fixedDeltaTime), .5f, 2.4f) : 1;
            }
            if (lampBlock == null) return;
            lampBlock.SetColor("_EmissionColor", signal ? new Color(2.4f, .95f, .14f) : Color.black);
            foreach (var lamp in turnLamps) lamp.SetPropertyBlock(lampBlock);
        }

        public bool ReachesLane(Vector3 lanePoint, Vector3 right, float halfWidth)
        {
            if (body is BoxCollider box)
            {
                var centre = transform.TransformPoint(box.center);
                float extent = .5f * (box.size.x * Mathf.Abs(Vector3.Dot(transform.right, right)) +
                    box.size.z * Mathf.Abs(Vector3.Dot(transform.forward, right)));
                return Mathf.Abs(Vector3.Dot(centre - lanePoint, right)) <= halfWidth + extent;
            }
            return Mathf.Abs(Vector3.Dot(transform.position - lanePoint, right)) <= halfWidth + ((CapsuleCollider)body).radius;
        }
    }
}
