using UnityEngine;

namespace ChaosHotel.Physics.Damage
{
    // 衝突の衝撃で体力を減らす。物・客・プレイヤーで共通
    //
    //   ダメージ = (衝撃 − damageThreshold) × damageScale     ※しきい値以下の衝撃はノーダメージ
    //
    // 衝撃は collision.impulse(物理エンジンが衝突を解決するのに加えた力積)。そっと置けばしきい値を超えないので壊れず、
    // 投げつけたり落としたりすると、強さに応じて体力が減る
    //
    // 触れ続けている間(OnCollisionStay)も同じ式で判定するので、しきい値を超える力で押し付け続けると少しずつ削れる
    // ただし自分の重さで床に乗っているだけの力は差し引く(置いてあるだけで体力が減らないように)
    [RequireComponent(typeof(Health))]
    public class ImpactDamage : MonoBehaviour
    {
        [Tooltip("これ以下の衝撃(N·s)はノーダメージ。柱のような丈夫な物は大きくする")]
        public float damageThreshold = 1f;
        [Tooltip("しきい値を超えた衝撃1あたりのダメージ")]
        public float damageScale = 1f;
        [Tooltip("この衝撃以上なら体力に関係なく一撃で0になる(ガラス向け)。0なら無効")]
        public float instantKillImpulse = 0f;
        [Tooltip("生成直後はこの秒数だけ衝撃を無視する(重なって生成された破片同士の反発を誤検知しないように)")]
        public float spawnGraceTime = 1f;

        Health health;
        Rigidbody body;
        float spawnTime;

        void Awake()
        {
            health = GetComponent<Health>();
            body = GetComponent<Rigidbody>();
            spawnTime = Time.time;
        }

        void OnCollisionEnter(Collision collision) => Check(collision, false);
        void OnCollisionStay(Collision collision) => Check(collision, true);

        void Check(Collision collision, bool staying)
        {
            if (health.IsDead) return;
            if (Time.time - spawnTime < spawnGraceTime) return; // 生成直後の重なり解消による反発を無視する

            // 時間で割らずに力積そのものを使う(割ると1ステップ0.02秒なので50倍に増幅され、しきい値が意味をなさなくなる)
            float impulse = collision.impulse.magnitude;

            // 触れ続けている時は、自分の重さで支えに乗っている分(質量×重力×1ステップ)を差し引く
            if (staying && body != null && !body.isKinematic)
                impulse -= body.mass * UnityEngine.Physics.gravity.magnitude * Time.fixedDeltaTime; // 名前空間 ChaosHotel.Physics と区別するため完全な名前で書く

            if (impulse <= damageThreshold || collision.contactCount == 0) return;

            float amount = instantKillImpulse > 0f && impulse >= instantKillImpulse
                ? health.Current
                : (impulse - damageThreshold) * damageScale;

            health.ApplyDamage(new DamageInfo
            {
                amount = amount,
                point = collision.GetContact(0).point,
                source = collision.gameObject,
            });
        }
    }
}
