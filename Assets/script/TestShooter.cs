using System;
using UnityEngine;
using UnityEngine.InputSystem;
using ChaosHotel.Physics.Damage;
using ChaosHotel.Physics.Fracture;

// 検証用: 右クリックで弾を発射する。体力やしきい値を狙った場所でピンポイントに試すためのツール
// マウスホイールで弾の速さ(パワー)を上げ下げできる。画面左下に今の速さ・運動量・運動エネルギーを表示する
// 数字キー 1〜4 で、視線の先に段階別の爆弾を爆発させる(重さの計測を同じ条件で繰り返すため)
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

    // 爆弾の段階。数字キーの1から順に割り当てる
    [Serializable]
    public struct BombLevel
    {
        [Tooltip("爆心でのエネルギー(J)。距離で (1 − 距離/半径)² に弱まる")]
        public float energy;
        [Tooltip("届く半径(m)")]
        public float radius;
    }

    [Header("爆弾(数字キー 1〜4)")]
    public BombLevel[] bombLevels =
    {
        new BombLevel { energy = 500f, radius = 2f },
        new BombLevel { energy = 2000f, radius = 3f },
        new BombLevel { energy = 8000f, radius = 4f },
        new BombLevel { energy = 30000f, radius = 6f },
    };
    [Tooltip("視線の先に何も無い時に爆発させる距離")]
    public float bombFallbackDistance = 10f;
    [Tooltip("動いている物に渡す、エネルギーのうち運動エネルギーになる割合")]
    [Range(0f, 1f)] public float bombKineticShare = 0.1f;
    [Tooltip("爆風で飛ばす速さの上限(m/s)")]
    public float bombMaxSpeed = 20f;

    string lastBomb = "";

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

        var keyboard = Keyboard.current;
        if (keyboard != null)
        {
            if (keyboard.digit1Key.wasPressedThisFrame) Bomb(0);
            if (keyboard.digit2Key.wasPressedThisFrame) Bomb(1);
            if (keyboard.digit3Key.wasPressedThisFrame) Bomb(2);
            if (keyboard.digit4Key.wasPressedThisFrame) Bomb(3);
        }
    }

    // 視線の先で爆発させる
    //   ・半径の中の体力を持つ物: 一番近い点でのエネルギー E × (1 − 距離/半径)² をダメージにする。
    //     力積は爆心から外向き(割れる物が止まっていれば、欠けた破片がその向きに押し出される)
    //   ・半径の中の動いている物: 同じエネルギーの bombKineticShare 倍を運動エネルギーとして、外向きに飛ばす
    void Bomb(int level)
    {
        if (level >= bombLevels.Length) return;
        var bomb = bombLevels[level];
        Vector3 center = UnityEngine.Physics.Raycast(transform.position, transform.forward, out var hit, 100f)
            ? hit.point
            : transform.position + transform.forward * bombFallbackDistance;

        // 1つの物に複数のコライダーがあっても1回だけダメージを与える(一番強く受けたコライダーで)
        var targets = new System.Collections.Generic.Dictionary<Health, (float energy, Vector3 point, Vector3 dir)>();
        var bodies = new System.Collections.Generic.Dictionary<Rigidbody, (float energy, Vector3 dir)>();
        foreach (var col in UnityEngine.Physics.OverlapSphere(center, bomb.radius))
        {
            // ClosestPoint は箱・球・カプセル・凸の MeshCollider でしか使えない(へこんだ MeshCollider や Terrain は外枠の箱で代用)
            bool exact = col is BoxCollider || col is SphereCollider || col is CapsuleCollider || (col is MeshCollider mc && mc.convex);
            Vector3 point = exact ? col.ClosestPoint(center) : col.bounds.ClosestPoint(center);
            float distance = Vector3.Distance(point, center);
            float falloff = Mathf.Clamp01(1f - distance / bomb.radius);
            float energy = bomb.energy * falloff * falloff;
            if (energy <= 0f) continue;
            Vector3 dir = (point - center).sqrMagnitude > 1e-6f ? (point - center).normalized : Vector3.up;

            var health = col.GetComponentInParent<Health>();
            if (health != null && (!targets.TryGetValue(health, out var t) || t.energy < energy))
                targets[health] = (energy, point, dir);

            var body = col.attachedRigidbody;
            if (body != null && !body.isKinematic && (!bodies.TryGetValue(body, out var b) || b.energy < energy))
                bodies[body] = (energy, dir);
        }

        foreach (var pair in bodies)
        {
            var body = pair.Key;
            if (body == null) continue;
            float speed = Mathf.Min(bombMaxSpeed, Mathf.Sqrt(2f * bombKineticShare * pair.Value.energy / body.mass));
            body.AddForce(pair.Value.dir * speed, ForceMode.VelocityChange);
        }

        foreach (var pair in targets)
        {
            if (pair.Key == null) continue;
            var (energy, point, dir) = pair.Value;
            // 力積の大きさは「弾と同じ質量の物がこのエネルギーで当たった時」の目安
            pair.Key.ApplyDamage(new DamageInfo { amount = energy, point = point, energy = energy, impulse = dir * Mathf.Sqrt(2f * bulletMass * energy) });
        }

        lastBomb = $"爆弾{level + 1}: {bomb.energy:F0}J 半径{bomb.radius:F0}m  体力 {targets.Count} 個 / 物体 {bodies.Count} 個";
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
        string text = $"弾: {bulletSpeed:F1} m/s  ({bulletMass:F1}kg)\n運動量 {momentum:F0} N·s / エネルギー {energy:F0} J\nホイールで調整 / 1〜4キーで爆弾\n{lastBomb}";
        GUI.Label(new Rect(10, Screen.height - 90, 420, 80), text, GUI.skin.box);
    }
}
