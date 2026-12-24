using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.Rendering;

namespace Armagan.AUI
{
    /// <summary>
    /// Ties an outermost view to the local player: &lt;view attach="..."&gt;. Added to the prefab root by
    /// the builder when the attribute is present, and driven at runtime through AuiView.SetAttach.
    ///
    /// A SEPARATE BEHAVIOUR ON PURPOSE. AuiView's contract is that nothing in it runs per frame; a
    /// followed panel has to. This is the same escape hatch AuiInputPanel uses: a sibling behaviour
    /// whose `enabled` is false whenever it has nothing to move, so a hidden view, a `front` view
    /// after its one placement, and attach="none" all cost nothing.
    ///
    /// IT MOVES THE ROOT AND NOTHING ELSE. AuiView never moves or deactivates its own GameObject,
    /// only `content`, so the two cannot fight. A wrist view out of sight is hidden by disabling the
    /// root Canvas and collider, never through content or its CanvasGroup: those belong to Show/Hide
    /// and its tweens, and touching them here would snap a fade half way.
    ///
    /// PostLateUpdate, NOT Update. Tracking data for the frame is final only after VRChat's own
    /// late update; placing a head-locked panel in Update leaves it one frame behind the head, which
    /// reads as a panel that swims whenever the player turns.
    ///
    /// THE WRIST MODE DOES NOT USE THE HAND'S ROTATION. The orientation of hand tracking data differs
    /// between controllers, and avatar bones differ between rigs, so a panel glued to a hand axis
    /// would sit differently for every player. Instead the panel stands upright just above the hand,
    /// faces the head, and shows while the player is looking at that hand from close by: the "glance
    /// at your watch" gesture, which needs positions only.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class AuiAttach : UdonSharpBehaviour
    {
        // Index = position in AuiSchema.AttachModes / AttachCorners. Append-only, like those lists.
        public const int MODE_NONE = 0, MODE_WRIST_LEFT = 1, MODE_WRIST_RIGHT = 2, MODE_CORNER = 3, MODE_FOLLOW = 4, MODE_FRONT = 5;
        public const int CORNER_BOTTOM_LEFT = 0, CORNER_BOTTOM_RIGHT = 1, CORNER_TOP_LEFT = 2, CORNER_TOP_RIGHT = 3;

        private const float REFERENCE_EYE_HEIGHT = 1.6f; // the eye height all metres here are meant for
        private const float FOLLOW_STILL_SPEED = 0.3f; // metres a second under which the player stands
        private const float WRIST_RANGE_SLACK = 1.2f;  // how much further a visible view may go
        private const float WRIST_CATCH_UP = 900f;     // about 3 cm behind a hand moving at 1 m/s

        [Header("Wiring (baked by the AUI builder)")]
        [HideInInspector] public AuiView view;
        [HideInInspector] public Canvas rootCanvas;
        [HideInInspector] public Collider rootCollider;
        /// <summary>The view has at least one control. A display-only view keeps its collider off so it never blocks a laser.</summary>
        [HideInInspector] public bool interactive;
        [HideInInspector] public int mode;
        [HideInInspector] public int corner;
        [HideInInspector] public float distance = 0.6f;

        [Header("All modes")]
        [Tooltip("Scale the view and its distances with the avatar's eye height, so it looks the same on a tall and a tiny avatar. All metres here are for an eye height of 1.6 m. A corner on a flat screen is not affected.")]
        public bool scaleWithAvatar = true;

        [Header("Wrist (VR)")]
        [Tooltip("Metres from the hand: x to the right, y up to the view's LOWER EDGE, z toward the head.")]
        public Vector3 wristOffset = new Vector3(0f, 0.07f, 0.03f);
        [Tooltip("The hand must be this close to the head (metres) to show the view.")]
        public float wristRange = 0.6f;
        [Tooltip("Degrees between the gaze and the hand at which the view appears.")]
        public float wristShowAngle = 24f;
        [Tooltip("Degrees at which it disappears again, from the hand or the view, whichever is nearer to the gaze. Larger than the show angle so it does not flicker at the edge.")]
        public float wristHideAngle = 36f;
        [Tooltip("Seconds the player must look before the view appears, so a hand passing by does not flash it.")]
        public float wristShowDelay = 0.12f;
        [Tooltip("Seconds of looking away before it disappears.")]
        public float wristHideDelay = 0.3f;
        [Tooltip("Seconds to grow out of the hand or shrink back into it. 0 switches at once.")]
        public float wristGrowTime = 0.12f;
        [Tooltip("Calms the trembling of a still hand. Lower is calmer, 0 turns it off.")]
        public float wristSmoothing = 12f;

        [Header("Corner (desktop, and the wrist fallback)")]
        [Tooltip("VR only: degrees from the centre of the view, x sideways, y up or down. A headset has no screen corner, so VR keeps angles.")]
        public Vector2 cornerAngles = new Vector2(27f, 15f);
        [Tooltip("Desktop: gap between the view and the screen's edges, as a fraction of the screen height.")]
        public float cornerMargin = 0.03f;
        [Tooltip("Desktop: the most of the screen's height (and width) the view may take; a bigger view is pushed further away until it fits.")]
        public float cornerMaxFraction = 0.9f;

        [Tooltip("VR only: how fast the view catches up with the head. Lower is calmer, 0 bolts it to the head.")]
        public float cornerSmoothing = 12f;

        [Header("Front")]
        [Tooltip("The view is placed at most this many degrees above or below eye level, however steeply the player looks.")]
        public float frontMaxPitch = 35f;

        [Header("Follow")]
        [Tooltip("Metres below eye level.")]
        public float followDrop = 0.12f;
        [Tooltip("The view recentres once the player has turned this far from it (degrees).")]
        public float followAngle = 38f;
        [Tooltip("...or moved this far from where it was placed for (metres).")]
        public float followSlack = 0.45f;
        [Tooltip("Higher is snappier. 0 jumps.")]
        public float followSpeed = 5f;

        private bool _viewShown;
        private int _wristMode;        // the wrist mode in effect, MODE_NONE outside it
        private bool _wristVisible;    // being looked at, delays included
        private float _wristTimer;     // how long the glance has disagreed with _wristVisible
        private float _wristGrow;      // 0 gone, 1 full size
        private bool _wristPlaced;     // _wristHand holds a value of this showing
        private Vector3 _wristHand;    // the smoothed hand, in the playspace
        private bool _scaled;          // _baseScale holds the scale to give back
        private Vector3 _baseScale;
        private Quaternion _cornerRot; // corner in VR: the smoothed head, in the playspace
        private float _followHeading;  // follow: where the player faces, degrees
        private float _followYaw, _followRadius, _followHeight; // follow: the view around the head, while gliding
        private Vector3 _lastHead;     // follow: the head one frame ago
        private bool _moving;          // follow: gliding to a new rest pose
        private bool _placed;          // follow / front: has a pose at all
        private Vector3 _restHead;     // follow: where the head was when the rest pose was chosen
        // A DELAYED EVENT CANNOT CARRY STATE, so the sleep after a hide is guarded by a sequence number:
        // Hide then Show inside the fade would otherwise put a visible view to sleep.
        private int _hideSeq, _pendingHideSeq;

        // ---------------------------------------------------------------- called by AuiView

        /// <summary>Show / ShowInstant. `front` places here, once.</summary>
        public void _OnViewShown()
        {
            _hideSeq++;
            _viewShown = true;
            _placed = false;
            _Apply();
        }

        /// <summary>Hide / HideInstant. Keeps following through the fade, then sleeps.</summary>
        public void _OnViewHidden()
        {
            _viewShown = false;
            _hideSeq++;
            _pendingHideSeq = _hideSeq;
            SendCustomEventDelayedSeconds(nameof(_SleepAfterHide), view != null ? view.hideDur + 0.05f : 0.05f);
        }

        public void _SleepAfterHide()
        {
            if (_pendingHideSeq != _hideSeq || _viewShown) return;
            if (_wristMode != MODE_NONE)
            {
                // The next Show starts from nothing, not from wherever the hand was now.
                LeaveWrist();
                SetWristRoot(false, false);
            }
            enabled = false;
        }

        /// <summary>A setter changed mode, corner or distance.</summary>
        public void _OnChanged()
        {
            _placed = false;
            _Apply();
        }

        // ---------------------------------------------------------------- internal

        private void Start()
        {
            // A NESTED VIEW HAS NO CANVAS TO MOVE. The builder does not add this component to one, but a
            // prefab dragged under another view by hand would otherwise fly to the player's wrist.
            if (view != null && view.parentView != null) { mode = MODE_NONE; enabled = false; return; }
            if (view != null)
            {
                view.EnsureStarted();
                _viewShown = view.IsVisible();
            }
            _Apply();
        }

        private void _Apply()
        {
            int m = EffectiveMode();
            bool wrist = m == MODE_WRIST_LEFT || m == MODE_WRIST_RIGHT;
            if (!wrist)
            {
                LeaveWrist();
                SetRootVisible(true);
            }
            if (m == MODE_NONE || !_viewShown) { enabled = false; return; }
            if (m == MODE_FRONT)
            {
                PlaceFront();
                enabled = false;
                return;
            }
            if (wrist && m != _wristMode)
            {
                // Another hand, or the first time: start hidden, the glance decides.
                LeaveWrist();
                _wristMode = m;
                SetWristRoot(false, false);
            }
            enabled = true;
            Tick();
        }

        /// <summary>Forget the hand, and give the root back the scale it had before the wrist mode.</summary>
        private void LeaveWrist()
        {
            _wristMode = MODE_NONE;
            _wristVisible = false;
            _wristPlaced = false;
            _wristTimer = 0f;
            _wristGrow = 0f;
            RestoreScale();
        }

        /// <summary>A wrist view has no wrist to sit on outside VR.</summary>
        private int EffectiveMode()
        {
            if (mode != MODE_WRIST_LEFT && mode != MODE_WRIST_RIGHT) return mode;
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (lp == null || !lp.IsUserInVR()) return MODE_CORNER;
            return mode;
        }

        public override void PostLateUpdate()
        {
            Tick();
        }

        private void Tick()
        {
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (lp == null) return;
            VRCPlayerApi.TrackingData head = lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
            int m = EffectiveMode();
            if (m == MODE_CORNER) TickCorner(head);
            else if (m == MODE_FOLLOW) _TickFollow(head.position, head.rotation, lp.GetAvatarEyeHeightAsMeters(), Time.deltaTime);
            else if (m == MODE_WRIST_LEFT) TickWristOf(lp, head, VRCPlayerApi.TrackingDataType.LeftHand);
            else if (m == MODE_WRIST_RIGHT) TickWristOf(lp, head, VRCPlayerApi.TrackingDataType.RightHand);
        }

        private void TickCorner(VRCPlayerApi.TrackingData head)
        {
            // DESKTOP: FROM THE SCREEN CAMERA'S OWN FRUSTUM. Fixed angles put the view somewhere
            // different for every FOV slider position and every window shape (a 27 degree yaw is past
            // the edge at a narrow FOV and well inside it on an ultrawide), so on a flat screen the
            // corner is computed from VRCCameraSettings.ScreenCamera's FieldOfView (vertical) and
            // Aspect, every frame, since both can change while the view is up.
            VRCCameraSettings cam = VRCCameraSettings.ScreenCamera;
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (cam != null && !cam.StereoEnabled && (lp == null || !lp.IsUserInVR()))
            {
                // On a flat screen only the share of the screen counts, which no avatar changes.
                RestoreScale();
                PlaceScreenCorner(cam);
                return;
            }

            if (lp == null) return;
            _TickCornerVR(head.position, head.rotation, lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Origin).rotation,
                lp.GetAvatarEyeHeightAsMeters(), Time.deltaTime);
        }

        /// <summary>One frame of a corner view in a headset. Plain values in, for the tests.</summary>
        public void _TickCornerVR(Vector3 headPos, Quaternion headRot, Quaternion originRot, float eyeHeight, float deltaTime)
        {
            float size = SizeFor(eyeHeight);
            ApplyScale(size);

            // SOFT, NOT BOLTED TO THE HEAD. Something that copies every tremble of the head cannot be
            // read and is tiring in a headset. In the playspace, so that a snap turn carries it along.
            Quaternion local = Quaternion.Inverse(originRot) * headRot;
            if (!_placed || cornerSmoothing <= 0f) _cornerRot = local;
            else _cornerRot = Quaternion.Slerp(_cornerRot, local, 1f - Mathf.Exp(-cornerSmoothing * deltaTime));
            _placed = true;
            Quaternion view = originRot * _cornerRot;

            float yaw = (corner == CORNER_BOTTOM_LEFT || corner == CORNER_TOP_LEFT) ? -cornerAngles.x : cornerAngles.x;
            // Positive pitch looks down in Unity's Euler convention.
            float pitch = (corner == CORNER_BOTTOM_LEFT || corner == CORNER_BOTTOM_RIGHT) ? cornerAngles.y : -cornerAngles.y;
            Vector3 dir = view * Quaternion.Euler(pitch, yaw, 0f) * Vector3.forward;
            // PARALLEL TO THE VIEW PLANE, NOT TURNED TOWARD THE EYE. Turned toward the eye is what a wrist
            // panel wants, but in a corner the perspective of a wide desktop FOV shears it into a
            // trapezoid (seen in ClientSim at 27 degrees off axis). head.rotation as is: a uGUI canvas is
            // read looking ALONG its +Z, so the head's own forward is already the readable side.
            transform.SetPositionAndRotation(headPos + dir * (distance * size), view);
        }

        /// <summary>
        /// Put the view flush in a corner of the screen camera's frustum, `distance` metres out,
        /// parallel to the screen. The view's world size is its rect times its scale; if it would take
        /// more than cornerMaxFraction of the screen at `distance`, it is moved further out (same
        /// size on screen as any view that just fits) rather than hanging off the edge.
        /// </summary>
        private void PlaceScreenCorner(VRCCameraSettings cam)
        {
            float tanHalf = Mathf.Tan(cam.FieldOfView * 0.5f * Mathf.Deg2Rad);
            float aspect = cam.Aspect > 0.01f ? cam.Aspect : 16f / 9f;
            if (tanHalf <= 0.0001f) return;

            RectTransform rt = (RectTransform)transform;
            Rect r = rt.rect;
            Vector3 s = transform.lossyScale;
            float halfW = r.width * s.x * 0.5f;
            float halfH = r.height * s.y * 0.5f;

            float d = distance < 0.05f ? 0.05f : distance;
            float fit = cornerMaxFraction > 0.05f ? cornerMaxFraction : 0.05f;
            // Screen half-height at d is d * tanHalf; the view may use fit of the full height and width.
            float needH = (2f * halfH) / (fit * 2f * tanHalf);
            float needW = (2f * halfW) / (fit * 2f * tanHalf * aspect);
            if (needH > d) d = needH;
            if (needW > d) d = needW;
            // Never inside the near clip plane, or the view vanishes.
            float near = cam.NearClipPlane * 1.5f;
            if (d < near) d = near;

            float screenHalfH = d * tanHalf;
            float screenHalfW = screenHalfH * aspect;
            float margin = screenHalfH * 2f * cornerMargin;

            float sx = (corner == CORNER_BOTTOM_LEFT || corner == CORNER_TOP_LEFT) ? -1f : 1f;
            float sy = (corner == CORNER_BOTTOM_LEFT || corner == CORNER_BOTTOM_RIGHT) ? -1f : 1f;
            float x = sx * (screenHalfW - margin - halfW);
            float y = sy * (screenHalfH - margin - halfH);

            Quaternion rot = cam.Rotation;
            Vector3 pos = cam.Position + rot * new Vector3(x, y, d);
            // Parallel to the screen, read along the camera's forward (a uGUI canvas faces along +Z).
            transform.SetPositionAndRotation(pos, rot);
        }

        private void TickWristOf(VRCPlayerApi lp, VRCPlayerApi.TrackingData head, VRCPlayerApi.TrackingDataType type)
        {
            VRCPlayerApi.TrackingData hand = lp.GetTrackingData(type);
            VRCPlayerApi.TrackingData origin = lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Origin);
            _TickWrist(head.position, head.rotation, hand.position, origin.position, origin.rotation,
                lp.GetAvatarEyeHeightAsMeters(), Time.deltaTime);
        }

        /// <summary>
        /// One frame of the wrist mode. Plain values in, so the tests can drive it without a headset.
        /// </summary>
        public void _TickWrist(Vector3 headPos, Quaternion headRot, Vector3 handPos, Vector3 originPos, Quaternion originRot,
            float eyeHeight, float deltaTime)
        {
            float size = SizeFor(eyeHeight);

            Vector3 toHand = handPos - headPos;
            float range = toHand.magnitude;
            Vector3 gaze = headRot * Vector3.forward;
            float angle = range > 0.001f ? Vector3.Angle(gaze, toHand) : 180f;
            // READING THE VIEW IS LOOKING AT IT TOO. It stands above the hand, so measured to the hand
            // alone a tall view went away while the player read its first line.
            if (_wristVisible) angle = Mathf.Min(angle, Vector3.Angle(gaze, transform.position - headPos));

            // The range needs its own slack like the angle has, or the view flickers at arm's length.
            bool want = range <= wristRange * size * (_wristVisible ? WRIST_RANGE_SLACK : 1f)
                && angle <= (_wristVisible ? wristHideAngle : wristShowAngle);
            // A hand that only crosses the view must not flash the panel, and a short look away must not
            // take it from under the other hand's laser: the answer has to hold for a moment.
            if (want == _wristVisible) _wristTimer = 0f;
            else
            {
                _wristTimer += deltaTime;
                if (_wristTimer >= (want ? wristShowDelay : wristHideDelay))
                {
                    _wristVisible = want;
                    _wristTimer = 0f;
                }
            }

            _wristGrow = wristGrowTime > 0f
                ? Mathf.MoveTowards(_wristGrow, _wristVisible ? 1f : 0f, deltaTime / wristGrowTime)
                : (_wristVisible ? 1f : 0f);
            if (_wristGrow <= 0f)
            {
                SetWristRoot(false, false);
                _wristPlaced = false; // the next show starts at the hand, not where the last one ended
                return;
            }

            // SMOOTHED IN THE PLAYSPACE, NOT IN THE WORLD. Hand tracking trembles by a millimetre or so,
            // which small text shows and a laser on a small button feels. In world space the filter would
            // also trail behind walking and snap turns; the origin carries those, so they pass untouched.
            // The rate grows with the error: a still hand is calmed, a moving one is not left behind.
            Vector3 local = Quaternion.Inverse(originRot) * (handPos - originPos);
            if (!_wristPlaced || wristSmoothing <= 0f) _wristHand = local;
            else
            {
                float error = Vector3.Distance(local, _wristHand) / size;
                _wristHand = Vector3.Lerp(_wristHand, local, 1f - Mathf.Exp(-(wristSmoothing + error * WRIST_CATCH_UP) * deltaTime));
            }
            _wristPlaced = true;
            Vector3 anchor = originPos + originRot * _wristHand;

            Vector3 look = anchor - headPos;
            float lookDistance = look.magnitude;
            Vector3 ahead = lookDistance > 0.001f ? look / lookDistance : gaze;
            // UPRIGHT IN THE WORLD, NOT WITH THE HEAD. With the head's own up the view swung around the
            // hand at every tilt. Looking almost straight down there is no world up left to use, so the
            // head's takes over, and gradually, so that the view does not jump there.
            // Also for a player lying down or bent over past the vertical, whose up is the world's down.
            Vector3 worldUp = Vector3.ProjectOnPlane(Vector3.up, ahead).normalized;
            Vector3 headUp = Vector3.ProjectOnPlane(headRot * Vector3.up, ahead).normalized;
            float steep = Mathf.Max(Mathf.InverseLerp(0.85f, 0.98f, Mathf.Abs(ahead.y)),
                Mathf.InverseLerp(0f, -0.5f, Vector3.Dot(worldUp, headUp)));
            Vector3 up = worldUp * (1f - steep) + headUp * steep;
            if (up.sqrMagnitude < 0.0001f) up = headRot * Vector3.up;
            up = up.normalized;
            Vector3 right = Vector3.Cross(up, ahead);

            ApplyScale(size * Mathf.SmoothStep(0f, 1f, _wristGrow));
            // FROM THE VIEW'S LOWER EDGE. Measured from its middle, any view taller than a few centimetres
            // covered the hand and the controller. This also makes it grow out of the hand.
            RectTransform rt = (RectTransform)transform;
            float halfHeight = rt.rect.height * transform.lossyScale.y * 0.5f;
            Vector3 edge = anchor + right * (wristOffset.x * size) + up * (wristOffset.y * size) - ahead * (wristOffset.z * size);
            // Turned to the eye around that edge, not around the middle, or a tall view dips into the hand.
            Quaternion rot = Quaternion.LookRotation(edge + up * halfHeight - headPos, up);
            transform.SetPositionAndRotation(edge + rot * new Vector3(0f, halfHeight, 0f), rot);
            SetWristRoot(true, _wristVisible);
        }

        /// <summary>The canvas stays on while the view shrinks away, but nothing can be pressed any more.</summary>
        private void SetWristRoot(bool canvasOn, bool pressable)
        {
            if (rootCanvas != null && rootCanvas.enabled != canvasOn) rootCanvas.enabled = canvasOn;
            bool colliderOn = pressable && interactive;
            if (rootCollider != null && rootCollider.enabled != colliderOn) rootCollider.enabled = colliderOn;
        }

        /// <summary>One frame of the follow mode. Plain values in, for the tests.</summary>
        public void _TickFollow(Vector3 headPos, Quaternion headRot, float eyeHeight, float deltaTime)
        {
            float size = SizeFor(eyeHeight);
            ApplyScale(size);

            Vector3 flat = headRot * Vector3.forward;
            flat.y = 0f;
            // Looking straight up or down leaves no heading: keep the last one rather than spin.
            if (flat.sqrMagnitude > 0.0001f) _followHeading = Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg;
            float radius = distance * size;
            float height = -followDrop * size;

            // POLAR AROUND THE HEAD, NOT A POINT IN THE WORLD. A point gliding to where the head is now
            // trails a walking player by speed / followSpeed, 0.8 m at a walk, which is behind them; and
            // after an about-turn its straight way led through the player's face. An angle, a radius and
            // a height around the head do neither.
            Vector3 toPanel = transform.position - headPos;
            bool lost = toPanel.magnitude > radius * 3f + followSlack * size; // a teleport or a respawn
            if (!_placed || lost)
            {
                _placed = true;
                _moving = false;
                _restHead = headPos;
                PlaceAround(headPos, _followHeading, radius, height);
                _lastHead = headPos;
                return;
            }

            float headSpeed = deltaTime > 0f ? Vector3.Distance(headPos, _lastHead) / deltaTime : 0f;
            _lastHead = headPos;
            if (!_moving)
            {
                float yaw = Mathf.Atan2(toPanel.x, toPanel.z) * Mathf.Rad2Deg;
                bool turned = Mathf.Abs(Mathf.DeltaAngle(yaw, _followHeading)) > followAngle;
                bool walked = Vector3.Distance(headPos, _restHead) > followSlack * size;
                if (!turned && !walked) return;
                _moving = true;
                _followYaw = yaw;
                _followRadius = Mathf.Sqrt(toPanel.x * toPanel.x + toPanel.z * toPanel.z);
                _followHeight = toPanel.y;
            }

            // Exp, so that the glide takes the same time at 45 and at 144 frames a second.
            float t = followSpeed <= 0f ? 1f : 1f - Mathf.Exp(-followSpeed * deltaTime);
            _followYaw += Mathf.DeltaAngle(_followYaw, _followHeading) * t;
            _followRadius = Mathf.Lerp(_followRadius, radius, t);
            _followHeight = Mathf.Lerp(_followHeight, height, t);
            PlaceAround(headPos, _followYaw, _followRadius, _followHeight);

            // Not while the player still walks, or the view stops and starts every followSlack metres.
            if (Mathf.Abs(Mathf.DeltaAngle(_followYaw, _followHeading)) < 1f
                && Mathf.Abs(_followRadius - radius) < 0.01f * size
                && Mathf.Abs(_followHeight - height) < 0.01f * size
                && headSpeed < FOLLOW_STILL_SPEED * size)
            {
                _moving = false;
                _restHead = headPos;
            }
        }

        private void PlaceAround(Vector3 headPos, float yaw, float radius, float height)
        {
            Vector3 offset = Quaternion.Euler(0f, yaw, 0f) * new Vector3(0f, 0f, radius);
            offset.y = height;
            transform.SetPositionAndRotation(headPos + offset, Quaternion.LookRotation(offset, Vector3.up));
        }

        private void PlaceFront()
        {
            if (_placed) return;
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (lp == null) return;
            VRCPlayerApi.TrackingData head = lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
            _PlaceFrontOf(head.position, head.rotation, lp.GetAvatarEyeHeightAsMeters());
            _placed = true;
        }

        /// <summary>
        /// Once, where the player looks, then the view stays in the world. Upright, or a head held at a
        /// slant would leave it slanted for good; and not steeper than frontMaxPitch, or a player who
        /// looked at the ground would get it in the floor.
        /// </summary>
        public void _PlaceFrontOf(Vector3 headPos, Quaternion headRot, float eyeHeight)
        {
            float size = SizeFor(eyeHeight);
            ApplyScale(size);
            Vector3 forward = headRot * Vector3.forward;
            // Straight down or up the heading is in the head's up instead.
            Vector3 flat = Mathf.Abs(forward.y) < 0.999f ? forward : headRot * Vector3.up * -Mathf.Sign(forward.y);
            float yaw = Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg;
            float pitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(forward.y, -1f, 1f)) * Mathf.Rad2Deg, -frontMaxPitch, frontMaxPitch);
            Quaternion rot = Quaternion.Euler(pitch, yaw, 0f);
            transform.SetPositionAndRotation(headPos + rot * new Vector3(0f, 0f, distance * size), rot);
        }

        // ---------------------------------------------------------------- avatar size

        /// <summary>
        /// THE WORLD SCALES WITH THE AVATAR, METRES DO NOT. VRChat stretches the playspace so that the
        /// player's eyes sit at the avatar's. On a 4 m avatar a raised hand is over a metre from the head,
        /// so a wrist view with a fixed range never showed, and a panel 0.6 m away is a stamp held to the
        /// nose; on a tiny avatar the same panel is a billboard. Scaling the distances and the view
        /// together looks the same to every player.
        /// </summary>
        private float SizeFor(float eyeHeight)
        {
            return scaleWithAvatar && eyeHeight > 0.01f ? eyeHeight / REFERENCE_EYE_HEIGHT : 1f;
        }

        private void ApplyScale(float factor)
        {
            if (!_scaled) { _scaled = true; _baseScale = transform.localScale; }
            Vector3 scale = _baseScale * factor;
            if (transform.localScale != scale) transform.localScale = scale;
        }

        private void RestoreScale()
        {
            if (!_scaled) return;
            _scaled = false;
            transform.localScale = _baseScale;
        }

        private void SetRootVisible(bool visible)
        {
            if (rootCanvas != null) rootCanvas.enabled = visible;
            if (rootCollider != null) rootCollider.enabled = visible && interactive;
        }
    }
}
