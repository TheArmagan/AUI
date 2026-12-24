using NUnit.Framework;
using UnityEngine;

namespace Armagan.AUI.Tests
{
    /// <summary>
    /// The attach modes, driven with made-up head and hand poses. They prove the arithmetic and the
    /// timing; how it feels in a headset only a headset can tell.
    /// </summary>
    public class AuiAttachTests
    {
        private const float Dt = 1f / 72f;
        private const float EyeHeight = 1.6f;
        private const float Height = 0.08f; // the view's, in metres

        private GameObject _go;
        private AuiAttach _attach;
        private Canvas _canvas;
        private BoxCollider _collider;
        private Vector3 _head, _hand, _originPos;
        private Quaternion _headRot, _originRot;
        private float _eyeHeight;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject("Wrist", typeof(RectTransform), typeof(Canvas), typeof(BoxCollider));
            _canvas = _go.GetComponent<Canvas>();
            _canvas.renderMode = RenderMode.WorldSpace;
            _collider = _go.GetComponent<BoxCollider>();
            ((RectTransform)_go.transform).sizeDelta = new Vector2(150f, Height * 1000f);
            _go.transform.localScale = Vector3.one * 0.001f;
            _attach = _go.AddComponent<AuiAttach>();
            _attach.rootCanvas = _canvas;
            _attach.rootCollider = _collider;
            _attach.interactive = true;
            _canvas.enabled = false;
            _collider.enabled = false;

            _eyeHeight = EyeHeight;
            _originPos = Vector3.zero;
            _originRot = Quaternion.identity;
            _head = new Vector3(0f, 1.6f, 0f);
            _hand = _head + new Vector3(-0.05f, -0.25f, 0.35f);
            LookAt(_hand);
        }

        [TearDown]
        public void TearDown()
        {
            Object.DestroyImmediate(_go);
        }

        private void LookAt(Vector3 point) { _headRot = Quaternion.LookRotation(point - _head, Vector3.up); }

        private void Run(float seconds)
        {
            for (float t = 0f; t < seconds; t += Dt) Step();
        }

        private void Step() { _attach._TickWrist(_head, _headRot, _hand, _originPos, _originRot, _eyeHeight, Dt); }

        /// <summary>The middle of the view's lower edge.</summary>
        private Vector3 LowerEdge()
        {
            Transform t = _go.transform;
            return t.position - t.up * (((RectTransform)t).rect.height * t.lossyScale.y * 0.5f);
        }

        [Test]
        public void AppearsAfterAGlanceAndNotBefore()
        {
            Run(0.05f);
            Assert.IsFalse(_canvas.enabled, "a hand passing by must not flash the view");
            Run(0.5f);
            Assert.IsTrue(_canvas.enabled);
            Assert.IsTrue(_collider.enabled);
            Assert.AreEqual(0.001f, _go.transform.localScale.x, 1e-6f);
        }

        [Test]
        public void StandsAboveTheHandWhateverItsHeight()
        {
            foreach (float mm in new[] { 40f, 80f, 300f })
            {
                ((RectTransform)_go.transform).sizeDelta = new Vector2(150f, mm);
                Run(0.6f);
                Assert.AreEqual(Mathf.Sqrt(0.07f * 0.07f + 0.03f * 0.03f), Vector3.Distance(LowerEdge(), _hand), 0.02f, mm + " mm high");
                Assert.Greater(LowerEdge().y, _hand.y, mm + " mm high");
            }
        }

        [Test]
        public void FitsTheAvatarsSize()
        {
            foreach (float times in new[] { 0.2f, 3f })
            {
                TearDown();
                SetUp();
                _eyeHeight = EyeHeight * times;
                _hand = _head + (_hand - _head) * times;
                Run(0.6f);
                Assert.IsTrue(_canvas.enabled, times + " times as tall");
                Assert.AreEqual(0.001f * times, _go.transform.localScale.x, 1e-5f);
                Assert.AreEqual(0.076f * times, Vector3.Distance(LowerEdge(), _hand), 0.02f * times);
            }
        }

        [Test]
        public void StaysWhileTheViewItselfIsRead()
        {
            ((RectTransform)_go.transform).sizeDelta = new Vector2(150f, 400f);
            Run(0.6f);
            Vector3 middle = _go.transform.position;
            Assert.Greater(Vector3.Angle(_hand - _head, middle - _head), 24f);
            LookAt(middle + (middle - _hand) * 0.3f);
            Run(1f);
            Assert.IsTrue(_canvas.enabled);
        }

        [Test]
        public void HidesOnlyAfterLookingAwayForAWhile()
        {
            Run(0.6f);
            _headRot = Quaternion.LookRotation(Vector3.back);
            Run(0.15f);
            LookAt(_hand);
            Run(0.1f);
            Assert.IsTrue(_canvas.enabled, "a short look away");
            Assert.IsTrue(_collider.enabled, "a short look away");
            _headRot = Quaternion.LookRotation(Vector3.back);
            Run(0.33f);
            Assert.IsFalse(_collider.enabled, "nothing can be pressed while it shrinks");
            Run(0.3f);
            Assert.IsFalse(_canvas.enabled);
        }

        [Test]
        public void DoesNotFlickerAtArmsLength()
        {
            _hand = _head + (_hand - _head).normalized * 0.59f;
            Run(0.6f);
            Assert.IsTrue(_canvas.enabled);
            for (int i = 0; i < 100; i++)
            {
                _hand = _head + (_hand - _head).normalized * (i / 25 % 2 == 0 ? 0.62f : 0.58f);
                Step();
                Assert.IsTrue(_canvas.enabled);
            }
        }

        [Test]
        public void HeadTiltDoesNotMoveIt()
        {
            Run(0.6f);
            Vector3 before = _go.transform.position;
            _headRot = _headRot * Quaternion.Euler(0f, 0f, 25f);
            Run(0.3f);
            Assert.Less(Vector3.Distance(before, _go.transform.position), 0.001f);
        }

        [Test]
        public void CalmsTremblingButKeepsUpWithTheHand()
        {
            Run(0.6f);
            Vector3 rest = _hand, before = _go.transform.position;
            float worst = 0f;
            for (int i = 0; i < 72; i++)
            {
                _hand = rest + new Vector3(i % 2 == 0 ? 0.001f : -0.001f, 0f, 0f);
                Step();
                if (i > 10) worst = Mathf.Max(worst, Vector3.Distance(before, _go.transform.position));
            }
            Assert.Less(worst, 0.0005f, "a trembling of 1 mm");

            _hand = rest;
            Run(0.5f);
            Vector3 offset = _go.transform.position - _hand;
            for (int i = 0; i < 14; i++) { _hand += Vector3.right * Dt; Step(); }
            Assert.Less(Vector3.Distance(offset, _go.transform.position - _hand), 0.05f, "a hand at 1 m/s");
        }

        [Test]
        public void WalkingAndTurningAddNoLag()
        {
            Run(0.6f);
            Vector3 local = _go.transform.position - _originPos;
            Vector3 step = new Vector3(0.08f, 0f, 0.02f); // about 6 m/s
            for (int i = 0; i < 30; i++)
            {
                _originPos += step;
                _head += step;
                _hand += step;
                Step();
                Assert.Less(Vector3.Distance(local, _go.transform.position - _originPos), 0.0005f);
            }

            Quaternion turn = Quaternion.Euler(0f, 45f, 0f);
            Vector3 before = _go.transform.position - _originPos;
            _head = _originPos + turn * (_head - _originPos);
            _hand = _originPos + turn * (_hand - _originPos);
            _originRot = turn * _originRot;
            _headRot = turn * _headRot;
            Step();
            Assert.Less(Vector3.Distance(turn * before, _go.transform.position - _originPos), 0.0005f, "a snap turn");
        }

        // ---------------------------------------------------------------- follow

        private void Follow(float dt = Dt) { _attach._TickFollow(_head, _headRot, _eyeHeight, dt); }

        private Vector3 FromHead() { return _go.transform.position - _head; }

        [Test]
        public void FollowRestsUntilThePlayerTurnsFarEnough()
        {
            _headRot = Quaternion.identity;
            Follow();
            Vector3 rest = _go.transform.position;
            Assert.AreEqual(0.6f, rest.z, 1e-4f);
            _headRot = Quaternion.Euler(20f, 30f, 10f);
            for (int i = 0; i < 72; i++) Follow();
            Assert.Less(Vector3.Distance(rest, _go.transform.position), 1e-4f);
            _headRot = Quaternion.Euler(0f, 90f, 0f);
            for (int i = 0; i < 144; i++) Follow();
            Assert.AreEqual(0.6f, FromHead().x, 0.02f);
        }

        [Test]
        public void FollowStaysInFrontOfAWalkingPlayer()
        {
            _headRot = Quaternion.identity;
            Follow();
            for (int i = 0; i < 144; i++)
            {
                _head += Vector3.forward * (4f * Dt);
                Follow();
                Assert.Greater(FromHead().z, 0.1f, "frame " + i);
                if (i > 72) Assert.AreEqual(0.6f, FromHead().z, 0.03f, "frame " + i);
            }
        }

        [Test]
        public void FollowGoesAroundTheHeadNotThroughIt()
        {
            _headRot = Quaternion.identity;
            Follow();
            _headRot = Quaternion.Euler(0f, 179f, 0f);
            for (int i = 0; i < 200; i++)
            {
                Follow();
                Assert.Greater(FromHead().magnitude, 0.5f, "frame " + i);
            }
            Assert.Less(FromHead().z, -0.55f);
        }

        [Test]
        public void FollowGlidesAlikeAtEveryFrameRate()
        {
            var ends = new float[2];
            for (int n = 0; n < 2; n++)
            {
                TearDown();
                SetUp();
                int fps = n == 0 ? 36 : 144;
                _headRot = Quaternion.identity;
                Follow(1f / fps);
                _headRot = Quaternion.Euler(0f, 90f, 0f);
                for (int i = 0; i < fps / 4; i++) Follow(1f / fps);
                ends[n] = Mathf.Atan2(FromHead().x, FromHead().z) * Mathf.Rad2Deg;
            }
            Assert.AreEqual(ends[0], ends[1], 0.5f);
        }

        [Test]
        public void FollowComesAlongAtOnceAfterATeleport()
        {
            _headRot = Quaternion.identity;
            Follow();
            _head += new Vector3(50f, 3f, -20f);
            Follow();
            Assert.AreEqual(0.6f, FromHead().z, 1e-3f);
        }

        // ---------------------------------------------------------------- front, corner in VR

        [Test]
        public void FrontIsUprightAndNotInTheFloor()
        {
            foreach (Quaternion look in new[] { Quaternion.Euler(80f, 40f, 25f), Quaternion.Euler(90f, 40f, 0f), Quaternion.Euler(-90f, 40f, 0f), Quaternion.Euler(10f, 40f, -30f) })
            {
                _attach._PlaceFrontOf(_head, look, EyeHeight);
                Assert.AreEqual(0.6f, FromHead().magnitude, 1e-3f);
                Assert.Less(Mathf.Abs(_go.transform.right.y), 1e-3f, "slanted at " + look.eulerAngles);
                Assert.LessOrEqual(Mathf.Abs(Mathf.Asin(FromHead().normalized.y) * Mathf.Rad2Deg), 35.1f);
                Assert.AreEqual(40f, Mathf.Atan2(FromHead().x, FromHead().z) * Mathf.Rad2Deg, look.eulerAngles.z != 0f ? 60f : 0.1f);
            }
        }

        [Test]
        public void EveryModeFitsTheAvatarsSize()
        {
            _headRot = Quaternion.identity;
            _attach._PlaceFrontOf(_head, _headRot, 4.8f);
            Assert.AreEqual(1.8f, FromHead().z, 1e-3f);
            Assert.AreEqual(0.003f, _go.transform.localScale.x, 1e-6f);
            _attach._TickFollow(_head, _headRot, 0.32f, Dt);
            Assert.AreEqual(0.0002f, _go.transform.localScale.x, 1e-6f);
            _attach.scaleWithAvatar = false;
            _attach._PlaceFrontOf(_head, _headRot, 4.8f);
            Assert.AreEqual(0.6f, FromHead().z, 1e-3f);
            Assert.AreEqual(0.001f, _go.transform.localScale.x, 1e-6f);
        }

        [Test]
        public void CornerInVRCalmsTheHeadAndFollowsSnapTurns()
        {
            _headRot = Quaternion.identity;
            _attach._TickCornerVR(_head, _headRot, _originRot, EyeHeight, Dt);
            Vector3 rest = FromHead();
            float worst = 0f;
            for (int i = 0; i < 72; i++)
            {
                _attach._TickCornerVR(_head, Quaternion.Euler(0f, i % 2 == 0 ? 0.5f : -0.5f, 0f), _originRot, EyeHeight, Dt);
                worst = Mathf.Max(worst, Vector3.Angle(rest, FromHead()));
            }
            Assert.Less(worst, 0.2f, "a head trembling by half a degree");

            for (int i = 0; i < 72; i++) _attach._TickCornerVR(_head, _headRot, _originRot, EyeHeight, Dt);
            Quaternion turn = Quaternion.Euler(0f, 45f, 0f);
            _attach._TickCornerVR(_head, turn, turn, EyeHeight, Dt);
            Assert.Less(Vector3.Angle(turn * rest, FromHead()), 0.1f, "a snap turn");
        }

        // ---------------------------------------------------------------- wrist, looking down

        [Test]
        public void LookingStraightDownNeitherJumpsNorBreaks()
        {
            _hand = _head + new Vector3(0f, -0.4f, 0.3f);
            LookAt(_hand);
            Run(0.6f);
            Vector3 last = _go.transform.position;
            for (int i = 0; i <= 120; i++)
            {
                _hand = _head + new Vector3(0f, -0.4f, 0.3f * (1f - i / 60f)); // from in front to behind
                // The gaze follows the hand without the head rolling over.
                _headRot = Quaternion.Euler(Mathf.Atan2(0.4f, 0.3f * (1f - i / 60f)) * Mathf.Rad2Deg, 0f, 0f);
                Step();
                Vector3 now = _go.transform.position;
                Assert.IsFalse(float.IsNaN(now.x + now.y + now.z));
                Assert.Less(Vector3.Distance(last, now), 0.03f, "frame " + i);
                last = now;
            }
        }
    }
}
