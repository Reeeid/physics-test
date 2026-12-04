using System;
using UnityEngine;
using UnityEngine.InputSystem;
using ChaosHotel.Physics.Fracture;

// 検証用: 右クリックで弾を発射する。体力やしきい値を狙った場所でピンポイントに試すためのツール
// マウスホイールで弾の速さ(パワー)を上げ下げできる。画面左下に今の速さ・運動量・運動エネルギーを表示する
public class TestShooter : MonoBehaviour
{
    public float bulletSpeed = 25f;
    public float minSpeed = 2f;
    public float maxSpeed = 80f;
    [Tooltip("ホイール1目盛りで速さを何倍にするか")]
    public float speedStepRatio = 1.15f;
    public float bulletMass = 2f;
    public float bulletSize = 0.15f;
    public float bulletLifetime = 5f;
    public Color bulletColor = Color.red;
    [Tooltip("画面左下に仮の情報表示(OnGUI)を出す。Rive の HUD を使う時は HudController がオフにする")]
    public bool showDebugGui = true;

    public event Action Fired;                                              // 撃った瞬間(HUD の演出用)
    public float BulletEnergy => 0.5f * bulletMass * bulletSpeed * bulletSpeed; // 運動エネルギー(J)

    Material bulletMaterial; // 全部の弾で共有する(撃つたびに作るとマテリアルが増え続ける)

    void Update()
    {
        var mouse = Mouse.current;
        if (mouse == null) return;

        // ホイールの値は環境によって1目盛り=120だったり1だったりするので、向きだけを使う
        float scroll = mouse.scroll.ReadValue().y;
        if (scroll > 0f) bulletSpeed = Mathf.Min(maxSpeed, bulletSpeed * speedStepRatio);
        else if (scroll < 0f) bulletSpeed = Mathf.Max(minSpeed, bulletSpeed / speedStepRatio);

        if (mouse.rightButton.wasPressedThisFrame)
            Shoot();
    }

    void Shoot()
    {
        var bullet = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        bullet.name = "Bullet";
        bullet.transform.localScale = Vector3.one * bulletSize;
        bullet.transform.position = transform.position + transform.forward * 0.6f; // カメラのすぐ前から発射(自分に当たらないように)

        if (bulletMaterial == null)
            bulletMaterial = new Material(FractureShaders.DefaultLit) { color = bulletColor }; // URP が無くても null にならないシェーダー
        bullet.GetComponent<Renderer>().sharedMaterial = bulletMaterial;

        var rb = bullet.AddComponent<Rigidbody>();
        rb.mass = bulletMass;
        rb.linearVelocity = transform.forward * bulletSpeed;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic; // 高速なので貫通しないようにする

        bullet.AddComponent<PlayerProjectile>(); // 当たって体力を削ったら HUD がヒットマーカーを出す
        Destroy(bullet, bulletLifetime);
        Fired?.Invoke();
    }

    void OnDestroy()
    {
        if (bulletMaterial != null) Destroy(bulletMaterial);
    }

    void OnGUI()
    {
        if (!showDebugGui) return;
        float momentum = bulletMass * bulletSpeed; // 運動量 = 止まった物に当たった時の力積の目安
        float energy = BulletEnergy;
        string text = $"弾: {bulletSpeed:F1} m/s  ({bulletMass:F1}kg)\n運動量 {momentum:F0} N·s / エネルギー {energy:F0} J\nホイールで調整";
        GUI.Label(new Rect(10, Screen.height - 70, 320, 60), text, GUI.skin.box);
    }
}
