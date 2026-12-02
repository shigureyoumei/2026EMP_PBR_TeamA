using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PBR
{
    public sealed class ParticipantInput : MonoBehaviour
    {
        public readonly float[] Yaw = { -15, 15 };
        public readonly float[] Pitch = { 0, 0 };
        public readonly string[] Source = { "desktop", "desktop" };
        readonly int[] shots = new int[2];
        readonly Ray[] shotRays=new Ray[2];
        readonly float[] rawYaw = new float[2], offset = new float[2];
        readonly double[] received = { -999, -999 };
        [SerializeField] bool enableImuInEditor;
        public int Selected { get; private set; }
        public bool DesktopInput = true;
        public Vector3 Origin = new Vector3(0, 3, -6);
        public Camera[] Cameras;
        internal LargeSpaceProjection LargeSpace { get; set; }
        public bool Valid(int player) => Source[player] == "desktop" || Time.realtimeSinceStartupAsDouble - received[player] < .5;
        public Ray Aim(int player) => new Ray(Origin, Quaternion.Euler(-Pitch[player], Yaw[player], 0) * Vector3.forward);

        void Start()
        {
            if ((Application.isEditor && enableImuInEditor) || Array.IndexOf(Environment.GetCommandLineArgs(), "-pbr-imu") >= 0)
                ImuParticipantInput.Attach(this);
        }

        // The external and IMU adapters submit input on Unity's main thread.
        public void SubmitOrientation(int player, float yawDegrees, float pitchDegrees = 0)
        {
            if (player >= 0 && player < 2) ApplyOrientation(player, yawDegrees, pitchDegrees, offset[player], "external");
        }

        internal void SubmitImuOrientation(int player, Vector3 forward)
        {
            float yaw = Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
            float pitch = Mathf.Asin(Mathf.Clamp(forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            ApplyOrientation(player, yaw, pitch, 0f, "imu");
        }

        void ApplyOrientation(int player, float yawDegrees, float pitchDegrees, float referenceYaw, string source)
        {
            if (!float.IsFinite(yawDegrees) || !float.IsFinite(pitchDegrees)) return;
            rawYaw[player] = yawDegrees;
            Yaw[player] = Mathf.DeltaAngle(referenceYaw, yawDegrees);
            Pitch[player] = Mathf.Clamp(pitchDegrees, -70, 70);
            Source[player] = source;
            received[player] = Time.realtimeSinceStartupAsDouble;
        }

        internal void MarkImuUnavailable(int player)
        {
            Source[player] = "imu";
            received[player] = double.NegativeInfinity;
        }

        public void CalibrateForward(int player) { if (player >= 0 && player < 2) { offset[player] = rawYaw[player]; Yaw[player] = 0; } }
        public void SubmitButton(int player) { if (player >= 0 && player < 2){ shots[player] = 1;shotRays[player]=Aim(player);} }

        internal void SubmitImuButtons(int player, int count)
        {
            shots[player] += count;
            shotRays[player] = Aim(player);
        }

        public bool ConsumeShot(int player)
        {
            if (shots[player] == 0) return false;
            shots[player]--;
            return true;
        }
        public bool ConsumeShot(int player,out Ray ray){ray=shotRays[player];return ConsumeShot(player);}
        public void ClearShots() { shots[0] = shots[1] = 0; }
        public bool TryPointerRay(Vector2 position,out Ray ray)
        {
            if (LargeSpace) return LargeSpace.TryPointerRay(position, Mouse.current?.displayIndex.ReadValue() ?? 0, out ray);
            if(Cameras!=null)foreach(var camera in Cameras)
                if(camera && camera.isActiveAndEnabled && camera.pixelRect.Contains(position))
                {ray=new Ray(Origin,camera.ScreenPointToRay(position).direction.normalized);return true;}
            ray=default;return false;
        }
        void Update()
        {
            if (!DesktopInput) return;
            var kb = Keyboard.current;
            var mouse = Mouse.current;
            if (kb != null && kb.tabKey.wasPressedThisFrame) Selected = 1 - Selected;
            bool mouseInView=false;
            if (Source[Selected] == "desktop" && mouse != null && Cameras != null)
            {
                Vector2 pos = mouse.position.ReadValue();
                if(TryPointerRay(pos,out var pointerRay))
                {
                    mouseInView=true;
                    Vector3 dir = pointerRay.direction;
                    Yaw[Selected] = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                    Pitch[Selected] = Mathf.Asin(dir.y) * Mathf.Rad2Deg;
                }
            }
            int other = 1 - Selected;
            if (kb != null && Source[other] == "desktop")
            {
                Yaw[other] += ((kb.rightArrowKey.isPressed ? 1 : 0) - (kb.leftArrowKey.isPressed ? 1 : 0)) * 50 * Time.unscaledDeltaTime;
                Pitch[other] = Mathf.Clamp(Pitch[other] + ((kb.upArrowKey.isPressed ? 1 : 0) - (kb.downArrowKey.isPressed ? 1 : 0)) * 35 * Time.unscaledDeltaTime, -65, 65);
            }
            if (mouse != null && mouseInView && mouse.leftButton.wasPressedThisFrame) SubmitButton(Selected);
            if (kb != null)
            {
                if (kb.fKey.wasPressedThisFrame) SubmitButton(0);
                if (kb.jKey.wasPressedThisFrame) SubmitButton(1);
            }
        }
    }
}
