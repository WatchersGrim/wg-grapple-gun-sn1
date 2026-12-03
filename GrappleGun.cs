using System.Collections.Generic;
using RootMotion.FinalIK;
using UnityEngine;

namespace WGGrappleGun
{
    [DefaultExecutionOrder(1000)]
    public class GrappleGun : PlayerTool
    {
        private const float MaxDistance = 35f;
        private const float PullAcceleration = 65f;
        private const float ReleaseMomentum = 0.65f;
        private const float GroundPullAcceleration = 18f;
        private const float GroundPullSpeedLimit = 5.5f;
        private const float GroundReleaseMomentum = 0.15f;
        private const float GroundSwingDrag = 1.25f;
        private const float MinBoostSpeed = 1.5f;
        private const float ArrivalDistance = 0.6f;
        private const float HookSpeed = 55f;
        private const float HookEmbed = 0.06f;
        private const float RechargeTime = 2.5f;
        private const float BatteryFractionPerUse = 0.01f;
        private const float VisualAimDistance = 3f;
        private const int MaxRopeBends = 4;
        private const int CurveSections = 8;
        private const float RopeClearance = 0.04f;
        private static readonly Quaternion GripCant = Quaternion.AngleAxis(-12f, Vector3.forward);
        private static readonly Quaternion GripPitch = Quaternion.AngleAxis(6f, Vector3.right);
        private static readonly Quaternion LeftWristRoll = Quaternion.AngleAxis(-20f, Vector3.forward);
        private static readonly Vector3 GripInView = new Vector3(0.13f, -0.28f, 0.407f);

        public Transform front;

        public override string animToolName => "stasisrifle";

        internal bool NeedsNeutralGripReference => isDrawn && gripsLocked && !armPoseLocked &&
            holsterStartedAt < 0f && usingPlayer != null && !usingPlayer.cinematicModeActive;

        [SerializeField] internal Transform heldModel;
        [SerializeField] internal Material[] stasisShellMaterials;
        [SerializeField] internal FMODAsset launchSound;
        [SerializeField] internal FMOD_StudioEventEmitter latchSound;
        private ArmsController arms;
        private ArmsController poseRig;
        private Animator armsAnimator;
        private IKSolverFullBodyBiped armSolver;
        private Transform[] armBones;
        private Vector3[] armPositions;
        private Quaternion[] armRotations;
        private readonly Vector3[] solvedPositions = new Vector3[6];
        private readonly Quaternion[] solvedRotations = new Quaternion[6];
        private bool armPoseLocked;
        private bool samplingGrip;
        private float firstGripBlendAt = -1f;
        private readonly List<SupportFinger> supportFingers = new List<SupportFinger>(4);
        private SupportFinger supportThumb;
        private SupportFinger rearThumb;
        private SupportFinger rearMiddleFinger;
        private bool foundFingerRig;
        private float lockGripsAt;
        private float blendGripsFrom;
        private float holsterStartedAt = -1f;
        private bool gripsLocked;
        private float swimBlend;
        private float swayWeight;
        private float swayPhase;
        private Vector3 gripInView;

        private Vector3 hookPosition;
        private Collider anchorCollider;
        private Vector3 anchorPoint;
        private Vector3 launchPoint;
        private float launchTime;
        private float flightDuration;
        private readonly List<Transform> ropeSections = new List<Transform>(CurveSections);
        private readonly List<RopeBend> ropeBends = new List<RopeBend>(MaxRopeBends);
        private Vector3 ropeBow;
        private Vector3 previousPositionFromAnchor;
        private bool hasPreviousPosition;
        private readonly RaycastHit[] ropeHits = new RaycastHit[32];

        private readonly struct RopeBend
        {
            public readonly Collider Surface;
            private readonly Vector3 localPoint;

            public RopeBend(Collider surface, Vector3 point)
            {
                Surface = surface;
                localPoint = surface.transform.InverseTransformPoint(point);
            }

            public Vector3 Point => Surface.transform.TransformPoint(localPoint);
        }
        private bool attached;
        private float groundPullSpeed;
        private float groundReelLength;
        private bool groundLiftActive;
        private bool playedLatchSound;
        private float rechargeEndsAt;
        private float RechargeRemaining => Mathf.Max(0f, rechargeEndsAt - Time.time);

        public override void Awake()
        {
            base.Awake();
            if (front == null) front = transform;
            ropeSections.Add(CreateStasisShell("GrappleStasisLine"));
        }

        private Transform CreateStasisShell(string name)
        {
            var container = new GameObject(name).transform;
            container.gameObject.layer = gameObject.layer;
            container.SetParent(transform, false);
            container.gameObject.SetActive(false);
            if (stasisShellMaterials == null || stasisShellMaterials.Length == 0)
                return container;

            var shell = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            shell.name = "Shell";
            shell.layer = container.gameObject.layer;
            shell.transform.SetParent(container, false);
            Object.DestroyImmediate(shell.GetComponent<Collider>());
            Bounds bounds = shell.GetComponent<MeshFilter>().sharedMesh.bounds;
            var size = bounds.size;
            Vector3 normalize = new Vector3(1f / size.x, 1f / size.y, 1f / size.z);
            Quaternion axis = Quaternion.AngleAxis(90f, Vector3.right);
            shell.transform.localRotation = axis;
            shell.transform.localScale = normalize;
            shell.transform.localPosition = -(axis * Vector3.Scale(bounds.center, normalize));
            var renderer = shell.GetComponent<MeshRenderer>();
            renderer.sharedMaterials = stasisShellMaterials;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            return container;
        }

        public override void OnDraw(Player player)
        {
            base.OnDraw(player);
            CancelHolsterMotion();
            StartDraw();
            arms = player.armsController;
            armsAnimator = arms != null ? arms.GetComponent<Animator>() : null;
            if (armSolver != null)
            {
                armSolver.OnPreUpdate -= SetWristTargets;
                armSolver.OnPostUpdate -= ApplySolvedGrip;
                armSolver = null;
            }
            if (arms != null)
            {
                var ik = arms.GetComponent<FullBodyBipedIK>();
                if (ik != null)
                {
                    armSolver = ik.solver;
                    if (poseRig != arms || armBones == null)
                    {
                        poseRig = arms;
                        armPoseLocked = false;
                        var rig = ik.references;
                        armBones = new[]
                        {
                            rig.leftUpperArm, rig.leftForearm, rig.leftHand,
                            rig.rightUpperArm, rig.rightForearm, rig.rightHand
                        };
                        armPositions = new Vector3[armBones.Length];
                        armRotations = new Quaternion[armBones.Length];
                    }
                    armSolver.OnPreUpdate += SetWristTargets;
                    armSolver.OnPostUpdate += ApplySolvedGrip;
                }
            }
            swayWeight = 0f;
            swayPhase = 0f;
            swimBlend = 0f;
            UpdateHeldPose();
        }

        private void StartDraw()
        {
            gripsLocked = false;
            samplingGrip = false;
            firstGripBlendAt = -1f;
            lockGripsAt = Time.time + drawTime + 0.15f;
            blendGripsFrom = Time.time + drawTime * 0.55f;
        }

        internal void BeginHolsterMotion()
        {
            if (!isDrawn || holsterStartedAt >= 0f) return;
            holsterStartedAt = Time.time;
            ReleaseForHolster();
        }

        internal void CancelHolsterMotion()
        {
            holsterStartedAt = -1f;
        }

        private float HolsterProgress => holsterStartedAt < 0f ? 0f :
            Mathf.Clamp01((Time.time - holsterStartedAt) / Mathf.Max(0.01f, holsterTime));

        private void ApplySolvedGrip()
        {
            if (heldModel == null || leftHandIKTarget == null || rightHandIKTarget == null ||
                armSolver.leftHandEffector.target != leftHandIKTarget ||
                armSolver.rightHandEffector.target != rightHandIKTarget ||
                usingPlayer == null || usingPlayer.cinematicModeActive) return;

            if (samplingGrip)
            {
                ReadArmPose(armPositions, armRotations, relativeToGun: true);
                armPoseLocked = true;
                samplingGrip = false;
                firstGripBlendAt = Time.time;
                ApplyHeldPose();
                if (swimBlend == 0f)
                {
                    for (int i = 0; i < armBones.Length; i++)
                    {
                        var bone = armBones[i];
                        if (bone != null)
                            bone.SetPositionAndRotation(heldModel.TransformPoint(solvedPositions[i]),
                                heldModel.rotation * solvedRotations[i]);
                    }
                }
            }
            else if (!armPoseLocked)
            {
                ReadArmPose(solvedPositions, solvedRotations, relativeToGun: true);
            }

            float poseWeight = GripRotationWeight;
            bool firstGripBlend = firstGripBlendAt >= 0f && Time.time < firstGripBlendAt + 0.20f;
            if (firstGripBlend)
                poseWeight *= Mathf.SmoothStep(0f, 1f, (Time.time - firstGripBlendAt) / 0.20f);
            if (armPoseLocked)
            {
                float armLockWeight = poseWeight * swimBlend;
                if (swimBlend > 0f && (armLockWeight > 0f || firstGripBlend))
                {
                    if (!firstGripBlend)
                        ReadArmPose(solvedPositions, solvedRotations, relativeToGun: false);

                    for (int i = 0; i < armBones.Length; i++)
                    {
                        var bone = armBones[i];
                        if (bone == null) continue;
                        Vector3 fromPosition = firstGripBlend
                            ? heldModel.TransformPoint(solvedPositions[i]) : solvedPositions[i];
                        Quaternion fromRotation = firstGripBlend
                            ? heldModel.rotation * solvedRotations[i] : solvedRotations[i];
                        bone.SetPositionAndRotation(
                            Vector3.Lerp(fromPosition, heldModel.TransformPoint(armPositions[i]), armLockWeight),
                            Quaternion.Slerp(fromRotation, heldModel.rotation * armRotations[i], armLockWeight));
                    }
                }

                float groundGripWeight = poseWeight * (1f - swimBlend);
                if (groundGripWeight > 0f)
                {
                    ConnectArmToGrip(0, Vector3.right * 0.001f, groundGripWeight);
                    ConnectArmToGrip(3, new Vector3(0.003f, 0.026f, 0f), groundGripWeight);
                }

                var leftWrist = armSolver.leftHandEffector.bone;
                if (leftWrist != null && leftWrist == armBones[2])
                    leftWrist.position += heldModel.right * (Mathf.Lerp(0.001f, 0.005f, swimBlend) * armLockWeight);

                var rightWrist = armSolver.rightHandEffector.bone;
                if (rightWrist != null && rightWrist == armBones[armBones.Length - 1])
                {
                    float lift = Mathf.Lerp(0.026f, 0.023f, swimBlend);
                    rightWrist.position += (heldModel.up * lift + heldModel.right * 0.003f) * armLockWeight;
                }
            }
            CurlSupportFingers();
        }

        private void ConnectArmToGrip(int firstBone, Vector3 clearance, float weight)
        {
            int wristIndex = firstBone + 2;
            var upperArm = armBones[firstBone];
            var forearm = armBones[firstBone + 1];
            var wrist = armBones[wristIndex];
            if (upperArm == null || forearm == null || wrist == null) return;

            Vector3 elbow = Vector3.Lerp(forearm.position,
                heldModel.TransformPoint(armPositions[firstBone + 1]), weight);
            Vector3 grip = Vector3.Lerp(wrist.position,
                heldModel.TransformPoint(armPositions[wristIndex] + clearance), weight);
            Quaternion wristRotation = Quaternion.Slerp(wrist.rotation,
                heldModel.rotation * armRotations[wristIndex], weight);

            Vector3 upperRest = heldModel.TransformDirection(armPositions[firstBone + 1] - armPositions[firstBone]);
            Vector3 lowerRest = heldModel.TransformDirection(armPositions[wristIndex] - armPositions[firstBone + 1]);
            Quaternion upperRotation = Quaternion.FromToRotation(upperRest, elbow - upperArm.position)
                * heldModel.rotation * armRotations[firstBone];
            Quaternion forearmRotation = Quaternion.FromToRotation(lowerRest, grip - elbow)
                * heldModel.rotation * armRotations[firstBone + 1];

            upperRotation = Quaternion.Slerp(upperArm.rotation, upperRotation, weight);
            forearmRotation = Quaternion.Slerp(forearm.rotation, forearmRotation, weight);

            upperArm.rotation = upperRotation;
            forearm.SetPositionAndRotation(elbow, forearmRotation);
            wrist.SetPositionAndRotation(grip, wristRotation);
        }

        private void ReadArmPose(Vector3[] positions, Quaternion[] rotations, bool relativeToGun)
        {
            Quaternion basis = relativeToGun ? Quaternion.Inverse(heldModel.rotation) : Quaternion.identity;
            for (int i = 0; i < armBones.Length; i++)
            {
                var bone = armBones[i];
                if (bone == null) continue;

                positions[i] = relativeToGun ? heldModel.InverseTransformPoint(bone.position) : bone.position;
                rotations[i] = relativeToGun ? basis * bone.rotation : bone.rotation;
            }
        }

        private void SetWristTargets()
        {
            RestoreSupportFingers();
            if (usingPlayer != null && usingPlayer.cinematicModeActive)
                StartDraw();
            ApplyHeldPose();
            var right = armSolver.rightHandEffector;
            var left = armSolver.leftHandEffector;
            samplingGrip = holsterStartedAt < 0f && !armPoseLocked && gripsLocked && CanSettleGrip &&
                Time.time >= lockGripsAt + 0.15f && heldModel != null &&
                rightHandIKTarget != null && leftHandIKTarget != null &&
                right.target == rightHandIKTarget && left.target == leftHandIKTarget &&
                right.bone != null && left.bone != null && SetLevelGripPose();

            float wristWeight = samplingGrip ? 1f : armPoseLocked ? GripRotationWeight : 0f;
            float positionWeight = GripRotationWeight;
            bool rightReady = SetWristTarget(right, rightHandIKTarget, arms.rightHandAttach, wristWeight, Quaternion.identity);
            bool leftReady = SetWristTarget(left, leftHandIKTarget, arms.leftHandAttach, wristWeight, LeftWristRoll);
            if (rightReady) right.positionWeight = positionWeight;
            if (leftReady) left.positionWeight = positionWeight;
            if (holsterStartedAt < 0f && !gripsLocked && rightReady && leftReady && CanSettleGrip && Time.time >= lockGripsAt)
            {
                lockGripsAt = Time.time;
                gripsLocked = true;
            }
        }

        private bool CanSettleGrip => usingPlayer != null && !usingPlayer.cinematicModeActive &&
            (armsAnimator == null || !armsAnimator.IsInTransition(0));

        private bool SetLevelGripPose()
        {
            var camera = MainCamera.camera;
            if (camera == null) return false;

            Transform view = camera.transform;
            Vector3 forward = Vector3.Cross(Vector3.ProjectOnPlane(view.right, Vector3.up), Vector3.up).normalized;
            if (forward.sqrMagnitude < 0.001f) return false;
            Quaternion level = Quaternion.LookRotation(forward, Vector3.up);
            Vector3 grip = view.position + level * GripInView;
            Vector3 aim = view.position + forward * VisualAimDistance;
            heldModel.SetPositionAndRotation(grip, Quaternion.LookRotation(aim - grip, Vector3.up) * GripCant * GripPitch);
            return true;
        }

        private float DrawGripWeight => gripsLocked ? 1f :
            Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(blendGripsFrom, lockGripsAt - 0.15f, Time.time));

        private float GripRotationWeight => DrawGripWeight *
            (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.25f, 0.85f, HolsterProgress)));

        private void CurlSupportFingers()
        {
            var hand = armSolver.leftHandEffector;
            if (leftHandIKTarget == null || hand.target != leftHandIKTarget || hand.bone == null) return;

            if (!foundFingerRig)
            {
                foundFingerRig = true;
                var animator = arms.GetComponent<Animator>();
                if (animator != null && animator.isHuman)
                {
                    AddSupportFinger(animator.GetBoneTransform(HumanBodyBones.LeftIndexProximal));
                    AddSupportFinger(animator.GetBoneTransform(HumanBodyBones.LeftMiddleProximal));
                    AddSupportFinger(animator.GetBoneTransform(HumanBodyBones.LeftRingProximal));
                    AddSupportFinger(animator.GetBoneTransform(HumanBodyBones.LeftLittleProximal));
                    supportThumb = SupportFinger.FromRoot(animator.GetBoneTransform(HumanBodyBones.LeftThumbProximal));
                    rearThumb = SupportFinger.FromRoot(animator.GetBoneTransform(HumanBodyBones.RightThumbProximal));
                    rearMiddleFinger = SupportFinger.FromRoot(animator.GetBoneTransform(HumanBodyBones.RightMiddleProximal));
                }
                if (supportFingers.Count == 0)
                {
                    foreach (Transform joint in hand.bone)
                    {
                        string name = joint.name.ToLowerInvariant();
                        if (name.Contains("index") || name.Contains("middle") || name.Contains("ring") ||
                            name.Contains("pinky") || name.Contains("little") || name.Contains("finger"))
                        {
                            if (!name.Contains("thumb")) AddSupportFinger(joint);
                        }
                    }
                }
                supportThumb ??= FindFinger(hand.bone, "thumb");
                var rightHand = armSolver.rightHandEffector.bone;
                rearThumb ??= FindFinger(rightHand, "thumb");
                rearMiddleFinger ??= FindFinger(rightHand, "middle");
            }

            Vector3 grip = leftHandIKTarget.parent.position + heldModel.up * 0.025f;
            float curlWeight = GripRotationWeight;
            if (curlWeight <= 0f) return;
            foreach (var finger in supportFingers) finger.Curl(grip, curlWeight);
            supportThumb?.LeanToward(heldModel.right, curlWeight);
            supportThumb?.OffsetRoot((heldModel.up * 0.002f + heldModel.forward * 0.004f) * curlWeight);
            Vector3 thumbClearanceDirection = heldModel.up + heldModel.right * 0.35f;
            rearThumb?.LeanToward(thumbClearanceDirection, 1.35f * curlWeight);
            float thumbLeft = Mathf.Lerp(0.005f, 0.003f, swimBlend);
            rearThumb?.OffsetRoot((heldModel.up * 0.004f - heldModel.right * thumbLeft) * curlWeight);
            rearMiddleFinger?.OffsetRoot((-heldModel.right * 0.005f - heldModel.up * 0.002f) * curlWeight);
        }

        private static SupportFinger FindFinger(Transform hand, string name)
        {
            if (hand == null) return null;
            foreach (Transform joint in hand)
            {
                if (!joint.name.ToLowerInvariant().Contains(name)) continue;
                var finger = SupportFinger.FromRoot(joint);
                if (finger != null) return finger;
            }
            return null;
        }

        private void AddSupportFinger(Transform root)
        {
            var finger = SupportFinger.FromRoot(root);
            if (finger != null) supportFingers.Add(finger);
        }

        private void RestoreSupportFingers()
        {
            foreach (var finger in supportFingers) finger.Restore();
            supportThumb?.Restore();
            rearThumb?.Restore();
            rearMiddleFinger?.Restore();
        }

        private sealed class SupportFinger
        {
            private readonly Transform[] joints;
            private readonly Quaternion[] animated = new Quaternion[3];
            private readonly Quaternion[] posed = new Quaternion[3];
            private bool curled;
            private bool rootOffsetApplied;
            private Vector3 animatedRootPosition;
            private Vector3 posedRootPosition;

            public SupportFinger(Transform root, Transform middle, Transform tip)
            {
                joints = new[] { root, middle, tip };
            }

            public static SupportFinger FromRoot(Transform root)
            {
                if (root == null || root.childCount != 1) return null;
                var middle = root.GetChild(0);
                return middle.childCount == 1 ? new SupportFinger(root, middle, middle.GetChild(0)) : null;
            }

            public void LeanToward(Vector3 direction, float weight)
            {
                Vector3 along = joints[1].position - joints[0].position;
                ApplyBend(Vector3.Cross(along, direction), 11f * weight, -4f * weight);
            }

            public void OffsetRoot(Vector3 worldOffset)
            {
                var root = joints[0];
                animatedRootPosition = root.localPosition;
                root.position += worldOffset;
                posedRootPosition = root.localPosition;
                rootOffsetApplied = true;
            }

            public void Curl(Vector3 grip, float weight)
            {
                Vector3 along = joints[1].position - joints[0].position;
                ApplyBend(Vector3.Cross(along, grip - joints[1].position), 8f * weight, 4f * weight);
            }

            private void ApplyBend(Vector3 axis, float rootAngle, float angleStep)
            {
                if (axis.sqrMagnitude < 1e-10f) return;

                for (int i = joints.Length - 1; i >= 0; i--)
                {
                    var joint = joints[i];
                    animated[i] = joint.localRotation;
                    Vector3 localAxis = joint.InverseTransformDirection(axis.normalized);
                    joint.localRotation *= Quaternion.AngleAxis(rootAngle + angleStep * i, localAxis);
                    posed[i] = joint.localRotation;
                }
                curled = true;
            }

            public void Restore()
            {
                if (rootOffsetApplied)
                {
                    var root = joints[0];
                    if (root != null && root.localPosition == posedRootPosition)
                        root.localPosition = animatedRootPosition;
                    rootOffsetApplied = false;
                }
                if (!curled) return;
                for (int i = 0; i < joints.Length; i++)
                {
                    if (joints[i] != null && Quaternion.Angle(joints[i].localRotation, posed[i]) < 0.05f)
                        joints[i].localRotation = animated[i];
                }
                curled = false;
            }
        }

        private bool SetWristTarget(
            IKEffector hand, Transform target, Transform gripSocket,
            float wristWeight, Quaternion gripRoll)
        {
            if (target == null || hand.target != target || hand.bone == null) return false;

            if ((!gripsLocked || samplingGrip) && !armPoseLocked)
            {
                Vector3 wristOffset = gripSocket != null
                    ? Vector3.ClampMagnitude(hand.bone.position - gripSocket.position, 0.09f)
                    : Vector3.zero;
                Transform grip = target.parent;
                Quaternion worldRoll = grip.rotation * gripRoll * Quaternion.Inverse(grip.rotation);
                target.SetPositionAndRotation(grip.position + worldRoll * wristOffset, worldRoll * hand.bone.rotation);
            }
            hand.rotationWeight = wristWeight;
            return true;
        }

        public override void OnHolster()
        {
            CancelHolsterMotion();
            if (armSolver != null)
            {
                armSolver.OnPreUpdate -= SetWristTargets;
                armSolver.OnPostUpdate -= ApplySolvedGrip;
                armSolver = null;
            }
            RestoreSupportFingers();
            supportFingers.Clear();
            supportThumb = null;
            rearThumb = null;
            rearMiddleFinger = null;
            foundFingerRig = false;
            arms = null;
            armsAnimator = null;
            ReleaseForHolster();
            if (heldModel != null)
            {
                heldModel.localPosition = Vector3.zero;
                heldModel.localRotation = Quaternion.identity;
            }
            base.OnHolster();
        }

        public override bool OnRightHandDown()
        {
            if (attached) return true;
            float shotCost = energyMixin != null ? energyMixin.capacity * BatteryFractionPerUse : 0f;
            if (shotCost <= 0f || energyMixin.electronicsDisabled || energyMixin.charge < shotCost)
            {
                if (energyMixin != null && energyMixin.soundPowerDown != null)
                    FMODUWE.PlayOneShot(energyMixin.soundPowerDown, front != null ? front.position : transform.position);
                return true;
            }

            if (RechargeRemaining > 0f) return true;
            if (front == null) front = transform;

            Vector3 origin = transform.position;
            Vector3 direction = transform.forward;
            if (MainCamera.camera != null)
            {
                origin = MainCamera.camera.transform.position;
                direction = MainCamera.camera.transform.forward;
            }

            RaycastHit nearest = default;
            float nearestDistance = float.PositiveInfinity;
            foreach (var hit in Physics.RaycastAll(origin, direction, MaxDistance,
                         Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
            {
                var surface = hit.collider.transform;
                if (hit.distance >= nearestDistance || surface.IsChildOf(transform) ||
                    (usingPlayer != null && surface.IsChildOf(usingPlayer.transform))) continue;
                nearest = hit;
                nearestDistance = hit.distance;
            }
            if (nearest.collider != null && IsGrappleSurface(nearest.collider)) LaunchHook(nearest);
            return true;
        }

        private static bool IsGrappleSurface(Collider surface)
        {
            if (surface.gameObject.layer == LayerID.TerrainCollider) return true;

            return surface.GetComponentInParent<Base>() != null ||
                surface.GetComponentInParent<BaseCell>() != null ||
                surface.GetComponentInParent<Constructable>() != null ||
                surface.GetComponentInParent<SubRoot>() != null ||
                surface.GetComponentInParent<EscapePod>() != null ||
                surface.GetComponentInParent<Creature>() != null ||
                surface.GetComponentInParent<Vehicle>() != null;
        }

        public override bool OnRightHandUp()
        {
            if (attached) ReleaseGrapple();
            return true;
        }

        public override bool OnAltDown()
        {
            if (attached) ReleaseGrapple();
            return true;
        }

        public override string GetCustomUseText()
        {
            return "To Use: " + GameInput.FormatButton(GameInput.Button.RightHand) + ", Let Go To Release";
        }

        internal float BatteryLevel => energyMixin != null ? energyMixin.GetEnergyScalar() : 0f;

        private void LaunchHook(RaycastHit hit)
        {
            anchorCollider = hit.collider;
            anchorPoint = anchorCollider.transform.InverseTransformPoint(hit.point - hit.normal * HookEmbed);
            launchPoint = front.position;
            launchTime = Time.time;
            flightDuration = Mathf.Max(0.075f, Vector3.Distance(launchPoint, hit.point) / HookSpeed);
            hookPosition = launchPoint;
            attached = true;
            if (launchSound != null) FMODUWE.PlayOneShot(launchSound, launchPoint, 0.9f);
            UpdateRope();
        }

        private void Detach()
        {
            if (attached && groundLiftActive && usingPlayer != null && !IsSwimming &&
                usingPlayer.playerController.activeController is GroundMotor motor)
            {
                Vector3 velocity = motor.GetVelocity();
                velocity.y = Mathf.Min(velocity.y, 1.5f);
                motor.SetVelocity(velocity);
            }
            attached = false;
            groundPullSpeed = 0f;
            groundReelLength = 0f;
            groundLiftActive = false;
            anchorCollider = null;
            if (playedLatchSound && latchSound != null) latchSound.Stop();
            playedLatchSound = false;
            ropeBends.Clear();
            ropeBow = Vector3.zero;
            hasPreviousPosition = false;
            foreach (var section in ropeSections)
                if (section != null) section.gameObject.SetActive(false);
        }

        private bool UpdateAnchor()
        {
            if (!attached) return false;
            if (anchorCollider == null || !anchorCollider.enabled || !anchorCollider.gameObject.activeInHierarchy)
            {
                Detach();
                StartRecharge();
                return false;
            }
            Vector3 destination = anchorCollider.transform.TransformPoint(anchorPoint);
            float progress = Mathf.Clamp01((Time.time - launchTime) / flightDuration);
            hookPosition = Vector3.Lerp(launchPoint, destination, progress);
            if (progress >= 1f && latchSound != null)
            {
                latchSound.transform.position = hookPosition;
                if (!playedLatchSound)
                {
                    playedLatchSound = true;
                    latchSound.StartEvent();
                }
            }
            return true;
        }

        private void UpdateRope()
        {
            if (front == null) return;
            Vector3 start = front.position;
            Vector3 muzzle = start;
            float width = 0.032f + 0.003f * Mathf.Sin(Time.time * 5f);
            bool curved = ropeBow.sqrMagnitude > 0.000001f;
            int firstLegSections = curved ? CurveSections : 1;
            int sectionCount = firstLegSections + ropeBends.Count;
            for (int i = 0; i < sectionCount; i++)
            {
                int leg = Mathf.Max(0, i - firstLegSections + 1);
                Vector3 end = leg < ropeBends.Count && ropeBends[leg].Surface != null
                    ? ropeBends[leg].Point : hookPosition;
                if (curved && i < firstLegSections)
                {
                    float t = (i + 1f) / CurveSections;
                    end = Vector3.Lerp(muzzle, hookPosition, t) + ropeBow * (4f * t * (1f - t));
                }
                if (i == ropeSections.Count)
                {
                    ropeSections.Add(CreateStasisShell("GrappleStasisLine"));
                }
                UpdateRopeSection(ropeSections[i], start, end, width);
                start = end;
            }
            for (int i = sectionCount; i < ropeSections.Count; i++)
                ropeSections[i].gameObject.SetActive(false);
        }

        private void UpdateRopeBow()
        {
            if (front == null || usingPlayer == null)
            {
                ropeBow = Vector3.zero;
                hasPreviousPosition = false;
                return;
            }

            float dt = Time.deltaTime;
            if (dt <= 0f) return;
            Vector3 firstPoint = ropeBends.Count > 0 && ropeBends[0].Surface != null
                ? ropeBends[0].Point : hookPosition;
            Vector3 span = front.position - firstPoint;
            Vector3 movementSample = usingPlayer.transform.position - anchorCollider.transform.TransformPoint(anchorPoint);
            Vector3 targetBow = Vector3.zero;
            if (span.sqrMagnitude > 0.01f)
            {
                Vector3 movement = hasPreviousPosition ? (movementSample - previousPositionFromAnchor) / dt : Vector3.zero;
                Vector3 sideways = Vector3.ProjectOnPlane(movement, span);
                var camera = MainCamera.camera;
                if (camera != null)
                {
                    Vector3 strafe = Vector3.ProjectOnPlane(camera.transform.right, span) * GameInput.GetMoveDirection().x;
                    sideways += strafe * 1.5f;
                }
                targetBow = Vector3.ClampMagnitude(sideways * 0.055f, Mathf.Min(0.28f, span.magnitude * 0.045f));
                if (ropeBends.Count > 0)
                {
                    Vector3 midpoint = (front.position + firstPoint) * 0.5f + targetBow;
                    if (FindRopeObstruction(front.position, midpoint, out _) ||
                        FindRopeObstruction(midpoint, firstPoint, out _))
                        targetBow = Vector3.zero;
                }
            }

            previousPositionFromAnchor = movementSample;
            hasPreviousPosition = true;
            ropeBow = Vector3.Lerp(ropeBow, targetBow, 1f - Mathf.Exp(-9f * dt));
        }

        private static void UpdateRopeSection(Transform section, Vector3 start, Vector3 end, float width)
        {
            Vector3 span = end - start;
            float length = span.magnitude;
            bool visible = length > 0.05f;
            section.gameObject.SetActive(visible);
            if (!visible) return;

            Quaternion direction = Quaternion.FromToRotation(Vector3.forward, span);
            section.SetPositionAndRotation(start + span * 0.5f, direction);
            section.localScale = new Vector3(width, width, length + width * 0.5f);
        }

        private void UpdateRopeBends()
        {
            for (int i = ropeBends.Count - 1; i >= 0; i--)
            {
                Collider surface = ropeBends[i].Surface;
                if (surface == null || !surface.enabled || !surface.gameObject.activeInHierarchy)
                    ropeBends.RemoveAt(i);
            }

            Vector3 start = front.position;
            for (int i = 0; i < ropeBends.Count;)
            {
                Vector3 next = i + 1 < ropeBends.Count ? ropeBends[i + 1].Point : hookPosition;
                if (!FindRopeObstruction(start, next, out _))
                    ropeBends.RemoveAt(i);
                else
                    start = ropeBends[i++].Point;
            }

            start = front.position;
            for (int i = 0; i <= ropeBends.Count && ropeBends.Count < MaxRopeBends; i++)
            {
                Vector3 end = i < ropeBends.Count ? ropeBends[i].Point : hookPosition;
                if (FindRopeObstruction(start, end, out var hit) && TryFindBend(start, end, hit, out var bend))
                {
                    ropeBends.Insert(i, new RopeBend(hit.collider, bend));
                    return;
                }
                start = end;
            }
        }

        private bool FindRopeObstruction(Vector3 start, Vector3 end, out RaycastHit nearest)
        {
            nearest = default;
            Vector3 span = end - start;
            float length = span.magnitude;
            if (length <= 2f * RopeClearance) return false;
            Vector3 direction = span / length;
            int count = Physics.RaycastNonAlloc(start + direction * RopeClearance, direction, ropeHits,
                length - 2f * RopeClearance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            float nearestDistance = float.PositiveInfinity;
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = ropeHits[i];
                if (hit.collider == null || hit.distance >= nearestDistance) continue;
                Transform surface = hit.collider.transform;
                if (surface.IsChildOf(transform) ||
                    (usingPlayer != null && surface.IsChildOf(usingPlayer.transform))) continue;
                nearest = hit;
                nearestDistance = hit.distance;
            }
            return nearest.collider != null;
        }

        private bool TryFindBend(Vector3 start, Vector3 end, RaycastHit hit, out Vector3 bend)
        {
            Vector3 origin = hit.point + hit.normal * RopeClearance;
            Vector3 across = Vector3.Cross(hit.normal, Vector3.up).normalized;
            if (across.sqrMagnitude < 0.001f) across = Vector3.right;
            Vector3 up = Vector3.Cross(across, hit.normal);
            bend = default;
            for (float reach = 0.08f; reach <= 2.56f; reach *= 2f)
            {
                float bestLength = float.PositiveInfinity;
                for (int side = 0; side < 4; side++)
                {
                    Vector3 axis = side < 2 ? across : up;
                    if ((side & 1) != 0) axis = -axis;
                    Vector3 candidate = origin + axis * reach;
                    if (FindRopeObstruction(start, candidate, out _) ||
                        FindRopeObstruction(candidate, end, out _)) continue;

                    float inside = 0f;
                    float outside = reach;
                    for (int step = 0; step < 4; step++)
                    {
                        float middle = (inside + outside) * 0.5f;
                        Vector3 test = origin + axis * middle;
                        if (FindRopeObstruction(start, test, out _) || FindRopeObstruction(test, end, out _))
                            inside = middle;
                        else
                            outside = middle;
                    }
                    candidate = origin + axis * (outside + RopeClearance);
                    if (FindRopeObstruction(start, candidate, out _) ||
                        FindRopeObstruction(candidate, end, out _)) continue;
                    float pathLength = Vector3.Distance(start, candidate) + Vector3.Distance(candidate, end);
                    if (pathLength >= bestLength) continue;
                    bestLength = pathLength;
                    bend = candidate;
                }
                if (!float.IsPositiveInfinity(bestLength)) return true;
            }
            return false;
        }


        private void ReleaseGrapple()
        {
            if (HookHasArrived) ReleaseWithMomentum();
            Detach();
            StartRecharge();
        }

        private void ReleaseForHolster()
        {
            if (!attached) return;
            Detach();
            StartRecharge();
        }

        private void StartRecharge()
        {
            var battery = energyMixin != null ? energyMixin.GetBattery() : null;
            if (battery != null)
            {
                float cost = battery.capacity * BatteryFractionPerUse;
                if (GameModeUtils.RequiresPower() && !energyMixin.electronicsDisabled)
                    energyMixin.ConsumeEnergy(cost);
                else
                    battery.charge = Mathf.Max(0f, battery.charge - cost);
            }
            rechargeEndsAt = Time.time + RechargeTime;
        }

        public float SlotProgress => Mathf.Clamp01(1f - RechargeRemaining / RechargeTime);

        private bool IsSwimming => usingPlayer != null && usingPlayer.IsUnderwaterForSwimming();

        private void UpdateHeldPose()
        {
            swimBlend = Mathf.MoveTowards(swimBlend, IsSwimming ? 1f : 0f, Time.deltaTime * 4f);
            var arms = usingPlayer != null ? usingPlayer.armsController : null;
            Vector3 velocity = arms != null ? arms.GetSmoothedVelocity() : Vector3.zero;
            velocity.y *= swimBlend;
            float speed = Mathf.Clamp01(velocity.magnitude / Mathf.Lerp(3f, 4f, swimBlend));
            swayWeight = Mathf.MoveTowards(swayWeight, speed, Time.deltaTime * 3f);
            swayPhase = Mathf.Repeat(swayPhase + Time.deltaTime * Mathf.Lerp(7f, 4f, swimBlend), 2f * Mathf.PI);
            Vector3 sway = new Vector3(
                Mathf.Sin(swayPhase) * Mathf.Lerp(0.010f, 0.016f, swimBlend),
                Mathf.Sin(swayPhase * 2f) * Mathf.Lerp(0.013f, 0.009f, swimBlend), 0f) * swayWeight;
            gripInView = GripInView + sway;
            ApplyHeldPose();
        }

        private void ApplyHeldPose()
        {
            var camera = MainCamera.camera;
            if (heldModel == null || camera == null) return;

            var view = camera.transform;
            AimModel(view, view.TransformPoint(gripInView));
        }

        private void AimModel(Transform view, Vector3 grip)
        {
            Vector3 aimPoint = view.position + view.forward * VisualAimDistance;
            Quaternion rotation = Quaternion.LookRotation(aimPoint - grip, view.up) * GripCant * GripPitch;
            float drawWeight = DrawGripWeight;
            if (holsterStartedAt >= 0f)
            {
                float lower = Mathf.SmoothStep(0f, 1f, HolsterProgress);
                grip += (view.right * 0.07f - view.up * 0.50f - view.forward * 0.07f) * lower;
                rotation *= Quaternion.AngleAxis(22f * lower, Vector3.right);
            }
            else if (drawWeight < 1f && arms != null && arms.rightHandAttach != null && rightHandIKTarget != null)
            {
                if (armPoseLocked && armSolver != null)
                {
                    var wrist = armSolver.rightHandEffector.bone;
                    if (wrist != null && wrist == armBones[armBones.Length - 1])
                    {
                        Quaternion carried = wrist.rotation * Quaternion.Inverse(armRotations[armRotations.Length - 1]);
                        carried = Quaternion.RotateTowards(rotation, carried, 35f);
                        rotation = Quaternion.Slerp(carried, rotation, drawWeight);
                    }
                }
                Vector3 rearGrip = rightHandIKTarget.parent.localPosition;
                Vector3 handCarriedPosition = arms.rightHandAttach.position - rotation * rearGrip;
                grip = Vector3.Lerp(handCarriedPosition, grip, drawWeight);
            }
            heldModel.SetPositionAndRotation(grip, rotation);
        }

        private void LateUpdate()
        {
            if (!UpdateAnchor()) return;
            UpdateRopeBow();
            UpdateRope();
        }

        private void Update()
        {
            if (isDrawn) UpdateHeldPose();
        }

        private bool HookHasArrived => Time.time - launchTime >= flightDuration;

        private void FixedUpdate()
        {
            if (!UpdateAnchor() || !HookHasArrived || front == null) return;

            UpdateRopeBends();
            if (!IsSwimming) return;
            groundPullSpeed = 0f;
            groundReelLength = 0f;
            groundLiftActive = false;
            Vector3 pullPoint = GetPullTarget();
            Vector3 delta = pullPoint - front.position;
            float distance = delta.magnitude;
            if (distance < ArrivalDistance) return;

            Vector3 direction = delta / distance;

            if (usingPlayer != null)
            {
                var rb = usingPlayer.GetComponent<Rigidbody>();
                if (rb != null)
                    rb.AddForce(direction * PullAcceleration, ForceMode.Acceleration);
            }
        }

        private Vector3 GetPullTarget()
        {
            return ropeBends.Count > 0 && ropeBends[0].Surface != null ? ropeBends[0].Point : hookPosition;
        }

        internal Vector3 ApplyGroundPull(GroundMotor motor, Vector3 velocity)
        {
            if (!attached || !HookHasArrived || front == null || usingPlayer == null ||
                IsSwimming || usingPlayer.cinematicModeActive ||
                motor != usingPlayer.playerController.activeController) return velocity;

            Vector3 delta = GetPullTarget() - front.position;
            float distance = delta.magnitude;
            if (distance > 0.001f && (delta.y > distance * 0.05f || (groundLiftActive && !motor.grounded)))
                return ApplyGroundRopeTension(motor, velocity, delta / distance, distance);

            groundLiftActive = false;
            groundReelLength = 0f;
            if (distance < ArrivalDistance)
            {
                groundPullSpeed = 0f;
                return velocity;
            }

            groundPullSpeed = Mathf.MoveTowards(groundPullSpeed, GroundPullSpeedLimit,
                GroundPullAcceleration * Time.deltaTime);
            Vector3 direction = delta / distance;
            float speed = Mathf.Min(groundPullSpeed, (distance - ArrivalDistance) / Mathf.Max(Time.deltaTime, 0.001f));
            Vector3 horizontal = new Vector3(direction.x, 0f, direction.z);
            if (horizontal.sqrMagnitude < 0.0001f) return velocity;
            float horizontalSpeed = speed * horizontal.magnitude;
            horizontal.Normalize();
            return velocity + horizontal * Mathf.Max(0f, horizontalSpeed - Vector3.Dot(velocity, horizontal));
        }

        private Vector3 ApplyGroundRopeTension(GroundMotor motor, Vector3 velocity, Vector3 direction, float distance)
        {
            float dt = Mathf.Max(Time.deltaTime, 0.001f);
            if (!groundLiftActive)
            {
                groundReelLength = Mathf.Max(distance, ArrivalDistance);
                groundLiftActive = true;
            }

            groundPullSpeed = Mathf.MoveTowards(groundPullSpeed, GroundPullSpeedLimit, GroundPullAcceleration * dt);
            groundReelLength = Mathf.Max(ArrivalDistance, groundReelLength - groundPullSpeed * dt);
            if (distance + 0.02f < groundReelLength) return velocity;

            float radialSpeed = Vector3.Dot(velocity, direction);
            Vector3 tangent = velocity - direction * radialSpeed;
            if (!motor.grounded)
            {
                Vector3 previous = motor.GetVelocity();
                Vector3 horizontalLoss = new Vector3(previous.x - velocity.x, 0f, previous.z - velocity.z);
                tangent += Vector3.ProjectOnPlane(horizontalLoss, direction) * 0.8f;
                tangent *= Mathf.Exp(-GroundSwingDrag * dt);
            }

            float requestedSpeed = Mathf.Clamp((distance - groundReelLength) / dt, 0f, GroundPullSpeedLimit);
            if (radialSpeed < requestedSpeed || distance <= ArrivalDistance + 0.05f)
                radialSpeed = Mathf.MoveTowards(radialSpeed, requestedSpeed, GroundPullAcceleration * dt);

            Vector3 result = tangent + direction * radialSpeed;
            if (result.y > 0f && direction.y > 0f) motor.grounded = false;
            return result;
        }

        private void ReleaseWithMomentum()
        {
            if (usingPlayer == null) return;
            if (!IsSwimming)
            {
                if (groundPullSpeed > 0f && usingPlayer.playerController.activeController is GroundMotor motor)
                {
                    Vector3 velocity = motor.GetVelocity();
                    Vector3 horizontal = new Vector3(velocity.x, 0f, velocity.z);
                    if (horizontal.sqrMagnitude > MinBoostSpeed * MinBoostSpeed)
                        velocity += horizontal * GroundReleaseMomentum;
                    motor.SetVelocity(velocity);
                }
                return;
            }
            var rb = usingPlayer.GetComponent<Rigidbody>();
            if (rb == null) return;
            Vector3 v = rb.velocity;
            float speed = v.magnitude;
            if (speed > MinBoostSpeed)
                rb.AddForce(v.normalized * (speed * ReleaseMomentum), ForceMode.VelocityChange);
        }
    }
}
