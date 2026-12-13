using Game;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Animations.Rigging;

[RequireComponent(typeof(Animator), typeof(CharacterController))]
public class WizardController : MonoBehaviour
{
    private static readonly int MoveSpeed = Animator.StringToHash("MoveSpeed");
    private const AvatarIKGoal GrabHand = AvatarIKGoal.RightHand;
    private const float ReachDuration = 0.24f;
    private const float FingerPad = 0.008f;

    [SerializeField] private Camera viewCamera;
    [SerializeField] private BoxCollider stick;
    [SerializeField] private float gripHeight = 0.52f;
    [Header("Finger Grip")]
    [SerializeField] private RigBuilder fingerRigBuilder;
    [SerializeField] private ChainIKConstraint thumb;
    [SerializeField] private ChainIKConstraint indexFinger;
    [SerializeField] private ChainIKConstraint middleFinger;
    [SerializeField] private ChainIKConstraint ringFinger;
    [SerializeField] private ChainIKConstraint pinkyFinger;
    [SerializeField] private float walkSpeed = 2f;
    [SerializeField] private float runSpeed = 4f;

    private enum GrabState { Free, Reaching, Holding }

    private PlayerControls controls;
    private Animator animator;
    private CharacterController motor;
    private Transform shoulder;
    private Transform hand;
    private Vector3 cameraOffset;
    private Quaternion normalCameraRotation;
    private float normalCameraFieldOfView;
    private float closeUpFieldOfView = 38f;
    private float normalCameraNearClip;
    private bool showGripCloseUp;
    private Vector3 palmOffset;
    private Quaternion palmBasis;
    private float armLength;
    private float restingHeight;
    private float activeGripHeight;
    private float reachProgress;
    private float fingerWeight;
    private GrabState grabState;

    private void Awake()
    {
        controls = new PlayerControls();
        animator = GetComponent<Animator>();
        motor = GetComponent<CharacterController>();
        cameraOffset = viewCamera.transform.position - transform.position;
        normalCameraRotation = viewCamera.transform.rotation;
        normalCameraFieldOfView = viewCamera.fieldOfView;
        normalCameraNearClip = viewCamera.nearClipPlane;
        restingHeight = stick.transform.position.y;

        if (!animator.isHuman)
        {
            Debug.LogWarning("The wizard needs a valid Humanoid avatar for stick IK.", this);
            return;
        }

        shoulder = animator.GetBoneTransform(HumanBodyBones.RightUpperArm);
        Transform elbow = animator.GetBoneTransform(HumanBodyBones.RightLowerArm);
        hand = animator.GetBoneTransform(HumanBodyBones.RightHand);
        armLength = Vector3.Distance(shoulder.position, elbow.position)
            + Vector3.Distance(elbow.position, hand.position);

        Vector3 index = hand.InverseTransformPoint(animator.GetBoneTransform(HumanBodyBones.RightIndexProximal).position);
        Vector3 pinky = hand.InverseTransformPoint(animator.GetBoneTransform(HumanBodyBones.RightLittleProximal).position);
        Vector3 knuckles = (index + pinky) * 0.5f;
        palmBasis = Quaternion.LookRotation(knuckles, index - pinky);
        Vector3 stickScale = stick.transform.lossyScale;
        Vector2 halfWidth = new Vector2(stickScale.x, stickScale.z) * 0.5f;
        palmOffset = knuckles * 0.9f - palmBasis * Vector3.right * (halfWidth.x + FingerPad);

        // Bind the existing targets in wrist space so the fingers and stick follow the same IK pose.
        PlaceFingerTarget(thumb, HumanBodyBones.RightThumbProximal, HumanBodyBones.RightThumbDistal, halfWidth, -55f);
        PlaceFingerTarget(indexFinger, HumanBodyBones.RightIndexProximal, HumanBodyBones.RightIndexDistal, halfWidth, 115f);
        PlaceFingerTarget(middleFinger, HumanBodyBones.RightMiddleProximal, HumanBodyBones.RightMiddleDistal, halfWidth, 130f);
        PlaceFingerTarget(ringFinger, HumanBodyBones.RightRingProximal, HumanBodyBones.RightRingDistal, halfWidth, 120f);
        PlaceFingerTarget(pinkyFinger, HumanBodyBones.RightLittleProximal, HumanBodyBones.RightLittleDistal, halfWidth, 105f);
        SetFingerWeight(0f);
        if (fingerRigBuilder)
            fingerRigBuilder.enabled = true;
    }

    private void PlaceFingerTarget(
        ChainIKConstraint finger, HumanBodyBones proximalBone, HumanBodyBones distalBone, Vector2 halfWidth, float angle)
    {
        if (!finger)
            return;

        var data = finger.data;
        Transform proximal = animator.GetBoneTransform(proximalBone);
        Transform distal = animator.GetBoneTransform(distalBone);
        if (!proximal || !distal || !data.target)
        {
            Debug.LogWarning($"Could not bind {proximalBone} for the stick grip.", this);
            finger.weight = 0f;
            return;
        }

        // Get the live humanoid bones so a model reimport cannot leave the chain bound to a stale prefab link.
        data.root = proximal;
        if (!data.tip || !data.tip.IsChildOf(distal))
            data.tip = distal.childCount == 1 ? distal.GetChild(0) : distal;
        finger.data = data;
        Vector3 root = Quaternion.Inverse(palmBasis) * (hand.InverseTransformPoint(data.root.position) - palmOffset);
        float radians = angle * Mathf.Deg2Rad;
        float x = Mathf.Cos(radians);
        float z = Mathf.Sin(radians);
        // Intersect the ray with the stick's cross-section, leaving room for the fingertip pad.
        float distance = 1f / Mathf.Max(Mathf.Abs(x) / halfWidth.x, Mathf.Abs(z) / halfWidth.y) + FingerPad;

        data.target.SetParent(hand, false);
        data.target.localPosition = palmOffset + palmBasis * new Vector3(x * distance, root.y, z * distance);
    }

    private void SetFingerWeight(float weight)
    {
        if (!fingerRigBuilder)
            return;

        foreach (RigLayer layer in fingerRigBuilder.layers)
        {
            if (layer.rig)
                layer.rig.weight = weight;
        }
    }

    private void OnEnable() => controls.Player.Enable();

    private void OnDisable()
    {
        controls.Player.Disable();
        fingerWeight = 0f;
        SetFingerWeight(0f);
        if (grabState == GrabState.Holding && stick)
            PutStickDown();
        grabState = GrabState.Free;
        showGripCloseUp = false;
        UpdateCamera();
    }

    private void OnDestroy() => controls.Dispose();

    private void Update()
    {
        if (Keyboard.current?.vKey.wasPressedThisFrame == true)
            showGripCloseUp = !showGripCloseUp;

        float scroll = Mouse.current?.scroll.ReadValue().y ?? 0f;
        float zoom = Mathf.Clamp(scroll, -1f, 1f) * 4f;
        if (showGripCloseUp)
            closeUpFieldOfView = Mathf.Clamp(closeUpFieldOfView - zoom, 15f, 65f);
        else if (zoom != 0f)
            normalCameraFieldOfView = Mathf.Clamp(normalCameraFieldOfView - zoom, 25f, 85f);

        // Keep the hand open on approach and close the fingers as the wrist reaches the stick.
        float gripWeight = grabState == GrabState.Holding ? 1f
            : grabState == GrabState.Reaching ? Mathf.InverseLerp(0.65f, 1f, reachProgress)
            : 0f;
        fingerWeight = Mathf.MoveTowards(fingerWeight, gripWeight, Time.deltaTime * 12f);
        SetFingerWeight(fingerWeight);
        if (grabState == GrabState.Reaching)
        {
            animator.SetFloat(MoveSpeed, 0f);
            reachProgress = Mathf.MoveTowards(reachProgress, 1f, Time.deltaTime / ReachDuration);
            return;
        }

        if (Mouse.current?.leftButton.wasPressedThisFrame == true)
        {
            if (grabState == GrabState.Holding)
                PutStickDown();
            else if (TryStartReach())
                return;
        }

        Vector2 input = controls.Player.Move.ReadValue<Vector2>();
        Vector3 forward = Vector3.ProjectOnPlane(normalCameraRotation * Vector3.forward, Vector3.up).normalized;
        Vector3 direction = Vector3.ClampMagnitude(forward * input.y + (normalCameraRotation * Vector3.right) * input.x, 1f);
        float speed = controls.Player.Sprint.IsPressed() ? runSpeed : walkSpeed;

        if (direction.sqrMagnitude > 0.001f)
            transform.rotation = Quaternion.LookRotation(direction);
        motor.Move(direction * (speed * Time.deltaTime));
        animator.SetFloat(MoveSpeed, direction.magnitude * speed / runSpeed, 0.12f, Time.deltaTime);
    }

    private bool TryStartReach()
    {
        if (!hand || !shoulder)
            return false;

        Vector3 toStick = Vector3.ProjectOnPlane(stick.transform.position - transform.position, Vector3.up);
        Quaternion facing = toStick.sqrMagnitude > 0.001f
            ? Quaternion.LookRotation(toStick) * Quaternion.Euler(0f, -38f, 0f)
            : transform.rotation;
        Vector3 shoulderAtReach = transform.position
            + facing * (Quaternion.Inverse(transform.rotation) * (shoulder.position - transform.position));
        Vector3 wristToGrip = facing * Quaternion.Inverse(palmBasis) * palmOffset;

        // Let the hand grip lower or higher on the shaft when the authored grip is out of reach.
        float halfLength = stick.transform.lossyScale.y * 0.5f;
        float usableHalfLength = Mathf.Max(0f, halfLength - 0.07f);
        float reachableHeight = shoulderAtReach.y + wristToGrip.y - stick.transform.position.y;
        float contactHeight = Mathf.Clamp(gripHeight, -usableHalfLength, usableHalfLength);
        Vector3 wrist = stick.transform.position + Vector3.up * contactHeight - wristToGrip;
        if (Vector3.Distance(shoulderAtReach, wrist) > armLength * 0.96f)
        {
            contactHeight = Mathf.Clamp(reachableHeight, -usableHalfLength, usableHalfLength);
            wrist = stick.transform.position + Vector3.up * contactHeight - wristToGrip;
            if (Vector3.Distance(shoulderAtReach, wrist) > armLength * 0.96f)
                return false;
        }

        transform.rotation = facing;
        activeGripHeight = contactHeight;
        reachProgress = 0f;
        grabState = GrabState.Reaching;
        return true;
    }

    private Quaternion GripRotation => transform.rotation * Quaternion.Inverse(palmBasis);

    private Vector3 WristAt(Vector3 grip) => grip - GripRotation * palmOffset;

    private void OnAnimatorIK()
    {
        if (!hand || !shoulder)
            return;

        float weight = grabState == GrabState.Reaching
            ? Mathf.SmoothStep(0f, 1f, reachProgress)
            : grabState == GrabState.Holding ? 1f : 0f;
        animator.SetIKPositionWeight(GrabHand, weight);
        animator.SetIKRotationWeight(GrabHand, weight);
        animator.SetIKHintPositionWeight(AvatarIKHint.RightElbow, weight);
        if (weight <= 0f)
            return;

        Vector3 grip = grabState == GrabState.Reaching
            ? stick.transform.position + Vector3.up * activeGripHeight
            : shoulder.position + transform.right * 0.08f + transform.forward * 0.32f - Vector3.up * 0.20f;
        animator.SetIKPosition(GrabHand, WristAt(grip));
        animator.SetIKRotation(GrabHand, GripRotation);
        animator.SetIKHintPosition(AvatarIKHint.RightElbow, shoulder.position + transform.right * 0.4f - Vector3.up * 0.4f);
    }

    private void LateUpdate()
    {
        if (grabState == GrabState.Reaching && reachProgress >= 1f)
        {
            grabState = GrabState.Holding;
            stick.enabled = false;
        }

        if (grabState == GrabState.Holding)
        {
            Vector3 position = hand.TransformPoint(palmOffset) - Vector3.up * activeGripHeight;
            stick.transform.SetPositionAndRotation(position, transform.rotation);
        }

        UpdateCamera();
    }

    private void UpdateCamera()
    {
        if (!viewCamera)
            return;

        if (!showGripCloseUp || !hand)
        {
            viewCamera.transform.SetPositionAndRotation(transform.position + cameraOffset, normalCameraRotation);
            viewCamera.fieldOfView = normalCameraFieldOfView;
            viewCamera.nearClipPlane = normalCameraNearClip;
            return;
        }

        Vector3 grip = hand.TransformPoint(palmOffset);
        Vector3 offset = transform.forward * 0.43f - transform.right * 0.27f + Vector3.up * 0.16f;
        viewCamera.transform.SetPositionAndRotation(grip + offset, Quaternion.LookRotation(-offset));
        viewCamera.fieldOfView = closeUpFieldOfView;
        viewCamera.nearClipPlane = 0.03f;
    }

    private void PutStickDown()
    {
        Vector3 position = stick.transform.position;
        position.y = restingHeight;
        stick.transform.position = position;
        stick.enabled = true;
        grabState = GrabState.Free;
    }
}
