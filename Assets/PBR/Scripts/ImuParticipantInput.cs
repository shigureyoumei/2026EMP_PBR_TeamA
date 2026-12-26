using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PBR
{
    // Sample both receivers after their main-thread updates and before the experiment consumes input.
    [DefaultExecutionOrder(-50)]
    public sealed class ImuParticipantInput : MonoBehaviour
    {
        [Serializable]
        sealed class PlayerDevices
        {
            public ImuUdpReceiver head;
            public ImuUdpReceiver button;
            internal Vector2 referenceAim;
            internal int pendingPresses;
            internal bool headConnected;
            internal bool buttonConnected;

            public void QueuePress() => pendingPresses++;
        }

        static ImuParticipantInput active;
        [SerializeField] PlayerDevices[] players;
        ParticipantInput input;
        bool previousDesktopInput;

        internal static void Attach(ParticipantInput input)
        {
            if (active)
            {
                Debug.LogError("PBR IMU already owns the four receive ports.", input);
                return;
            }

            var prefab = Resources.Load<GameObject>("PBRImuInput");
            var bridge = prefab ? prefab.GetComponent<ImuParticipantInput>() : null;
            if (!bridge || bridge.players?.Length != 2 ||
                Array.Exists(bridge.players, pair => pair == null || !pair.head || !pair.button))
            {
                Debug.LogError("PBR IMU requires a receiver pair for each participant.", input);
                return;
            }

            var instance = Instantiate(bridge, input.transform);
            instance.input = input;
            instance.gameObject.SetActive(true);
        }

        void OnEnable()
        {
            if (!input) return;
            active = this;
            previousDesktopInput = input.DesktopInput;
            input.DesktopInput = false;
            input.ClearShots();
            for (int i = 0; i < players.Length; i++)
            {
                var pair = players[i];
                pair.referenceAim = Vector2.zero;
                input.MarkImuUnavailable(i);
                pair.button.ButtonDown += pair.QueuePress;
                pair.head.enabled = true;
                pair.button.enabled = true;
            }
            Debug.Log("PBR IMU: waiting for IMU1 / IMUBTN1 and IMU2 / IMUBTN2. Recenter heads with F1 / F2.", this);
        }

        void OnDisable()
        {
            if (active != this) return;
            active = null;
            for (int i = 0; i < players.Length; i++)
            {
                var pair = players[i];
                pair.button.ButtonDown -= pair.QueuePress;
                pair.head.enabled = false;
                pair.button.enabled = false;
                pair.pendingPresses = 0;
                pair.headConnected = pair.buttonConnected = false;
                if (input)
                {
                    input.MarkImuUnavailable(i);
                    if (previousDesktopInput) input.Source[i] = "desktop";
                }
            }
            if (input)
            {
                input.ClearShots();
                input.DesktopInput = previousDesktopInput;
            }
        }

        void Update()
        {
            if (active != this) return;
            var keyboard = Keyboard.current;
            bool recenterA = keyboard?.f1Key.wasPressedThisFrame == true;
            bool recenterB = keyboard?.f2Key.wasPressedThisFrame == true;

            for (int i = 0; i < players.Length; i++)
            {
                var pair = players[i];
                bool headConnected = Connected(pair.head);
                bool buttonConnected = Connected(pair.button) && pair.button.HasButton;
                bool wasReady = pair.headConnected && pair.buttonConnected;
                if (headConnected != pair.headConnected || buttonConnected != pair.buttonConnected)
                    Debug.Log($"PBR IMU participant {i + 1}: head {(headConnected ? "connected" : "waiting")}, button {(buttonConnected ? "connected" : "waiting")}.", this);
                pair.headConnected = headConnected;
                pair.buttonConnected = buttonConnected;

                if (headConnected)
                    UpdateHead(i, pair, i == 0 ? recenterA : recenterB);
                else
                    input.MarkImuUnavailable(i);

                int count = pair.pendingPresses;
                pair.pendingPresses = 0;
                // Drop presses recovered across a disconnect. Short gaps on a live connection keep the counter increments.
                if (count > 0 && wasReady && headConnected && buttonConnected && input.Valid(i))
                    input.SubmitImuButtons(i, count);
            }
        }

        void UpdateHead(int player, PlayerDevices pair, bool recenter)
        {
            if (recenter) pair.head.Recenter();

            Vector3 forward = pair.head.Rotation * Vector3.forward;
            var aim = new Vector2(Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg,
                Mathf.Asin(Mathf.Clamp(forward.y, -1f, 1f)) * Mathf.Rad2Deg);
            if (recenter)
            {
                // The receiver zeroes yaw. Save both angles from the same sample for a fixed aiming center.
                pair.referenceAim = aim;
                Debug.Log($"PBR IMU participant {player + 1}: head recentered.", this);
            }
            Vector2 relativeAim = aim - pair.referenceAim;
            // The EMP headsets report pitch opposite to the reticle's vertical direction.
            input.SubmitImuOrientation(player, relativeAim.x, -relativeAim.y);
        }

        static bool Connected(ImuUdpReceiver receiver) => receiver.isActiveAndEnabled && receiver.IsConnected;
    }
}
