using UnityEngine;
using UnityEngine.InputSystem;

// Main Cameraに付ける。クリックで正面のRigidbodyを位置+回転のバネで保持する
// 位置だけでなく回転も追従させることで「点を掴んでぶらぶらする」感触を防ぐ
public class Grabber : MonoBehaviour
{
    public float grabDistance = 4f;
    public float holdDistance = 1.5f;
    public float positionSpring = 60f;
    public float positionDamping = 10f;
    public float rotationSpring = 40f;
    public float rotationDamping = 10f;

    Rigidbody heldBody;
    Transform holdPoint;
    Vector3 grabLocalOffset;
    Quaternion grabRotationOffset;

    void Start()
    {
        holdPoint = new GameObject("HoldPoint").transform;
        holdPoint.SetParent(transform);
        holdPoint.localPosition = new Vector3(0f, 0f, holdDistance);
    }

    void Update()
    {
        var mouse = Mouse.current;
        if (mouse == null) return;

        if (mouse.leftButton.wasPressedThisFrame) TryGrab();
        if (mouse.leftButton.wasReleasedThisFrame) Release();
    }

    void TryGrab()
    {
        if (!Physics.Raycast(transform.position, transform.forward, out var hit, grabDistance))
            return;

        var body = hit.collider.attachedRigidbody;
        if (body == null || body.isKinematic)
            return;

        heldBody = body;
        // 掴んだ点とその瞬間の向きを保持。離すまでこの「持ち方」を保つ
        grabLocalOffset = heldBody.transform.InverseTransformPoint(hit.point);
        grabRotationOffset = Quaternion.Inverse(holdPoint.rotation) * heldBody.rotation;
    }

    void Release()
    {
        heldBody = null;
    }

    void FixedUpdate()
    {
        if (heldBody == null) return;

        // 位置: 掴んだ点がholdPointに来るように速度をバネで追従させる
        Vector3 grabWorldPoint = heldBody.transform.TransformPoint(grabLocalOffset);
        Vector3 posError = holdPoint.position - grabWorldPoint;
        Vector3 targetVelocity = posError * positionSpring;
        heldBody.linearVelocity = Vector3.Lerp(heldBody.linearVelocity, targetVelocity, positionDamping * Time.fixedDeltaTime);

        // 回転: 掴んだ瞬間の向きを保ったままholdPointの回転に追従させる(自由にスピンさせない)
        Quaternion targetRotation = holdPoint.rotation * grabRotationOffset;
        Quaternion rotError = targetRotation * Quaternion.Inverse(heldBody.rotation);
        rotError.ToAngleAxis(out float angle, out Vector3 axis);
        if (angle > 180f) angle -= 360f;
        if (Mathf.Abs(angle) > 0.01f)
        {
            Vector3 targetAngularVelocity = axis.normalized * (angle * Mathf.Deg2Rad) * rotationSpring;
            heldBody.angularVelocity = Vector3.Lerp(heldBody.angularVelocity, targetAngularVelocity, rotationDamping * Time.fixedDeltaTime);
        }
    }
}
