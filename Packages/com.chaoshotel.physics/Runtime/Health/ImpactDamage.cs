using UnityEngine;

namespace ChaosHotel.Physics.Damage
{
    // 衝突で吸収したエネルギーで体力を減らす。物・客・プレイヤーで共通
    //
    //   吸収エネルギー  E = J² / (2μ)          J = 衝突の力積(collision.impulse)、μ = 換算質量 = m₁m₂ / (m₁ + m₂)
    //   ダメージ        = (E − damageThreshold) × damageScale     ※しきい値以下はノーダメージ
    //
    // E は「完全にくっつく(跳ね返らない)衝突で失われる運動エネルギー」そのもの。反発の分は無視した簡略化。
    //   ・相手が動かない物(Rigidbody が無い・Kinematic)なら、その質量は無限大として μ = 自分の質量
    //   ・自分が動かない物(壁・柱)なら μ = 相手の質量
    //   ・両方とも同じ E を受ける(エネルギーを2つに分けない簡略化)。それぞれ自分の丈夫さと比べる
    // 力積そのもの(N·s)で判定していた頃は「歩いてぶつかったプレイヤー(60)」が「弾(50)」より強かったが、
    // エネルギーにすると 120J と 625J になり、速い物ほど強いという直感どおりの順になる。
    // 軽い物に重い物がゆっくり当たっても μ は軽い方に近くなるので、小さな箱を押しただけでは壊れない
    //
    // コールバックでは足し算だけして、ダメージにするのは HealthService の Tick でまとめて1回(後計算)。
    // 同じフレームに何度ぶつかっても判定は1回になり、同じフレームで何度も割れようとしない。サービスが無いシーンではその場で減らす
    //
    // 触れ続けている間(OnCollisionStay)は判定しない。置いた重さは仕事をしないので、エネルギーで考えるとダメージは 0 になる
    // (Stay のコールバックは全部の接触で毎ステップ呼ばれ、物が数千個になると重い、という性能上の理由もある)。
    // 押し付け続けて潰す挙動は、荷重のモデルを入れるかの判断の時に改めて扱う
    [RequireComponent(typeof(Health))]
    public class ImpactDamage : MonoBehaviour
    {
        [Tooltip("これ以下の吸収エネルギー(J)はノーダメージ。小さなこすれ・着地で体力が削れないようにする")]
        public float damageThreshold = 0.5f;
        [Tooltip("しきい値を超えたエネルギー1Jあたりのダメージ")]
        public float damageScale = 1f;
        [Tooltip("この吸収エネルギー(J)以上なら体力に関係なく一撃で0になる(ガラス向け)。0なら無効")]
        [UnityEngine.Serialization.FormerlySerializedAs("instantKillImpulse")]
        public float instantKillEnergy = 0f;
        [Tooltip("生成直後はこの秒数だけ衝撃を無視する(重なって生成された破片同士の反発を誤検知しないように)")]
        public float spawnGraceTime = 1f;

        Health health;
        Rigidbody body;
        float spawnTime;

        // まだダメージにしていない、このフレームの衝突(後計算)
        float pendingEnergy;      // 合計
        Vector3 pendingImpulse;   // 力積の合計(自分が押される向き)
        float strongestEnergy;    // 一番強かった衝突(割れ始めの点と相手はこれにする)
        Vector3 strongestPoint;
        GameObject strongestSource;
        bool queued;

        public Health Health => health;

        void Awake()
        {
            health = GetComponent<Health>();
            body = GetComponent<Rigidbody>();
            spawnTime = Time.time;
        }

        void OnCollisionEnter(Collision collision)
        {
            if (health.IsDead || collision.contactCount == 0) return;
            if (Time.time - spawnTime < spawnGraceTime) return; // 生成直後の重なり解消による反発を無視する

            float energy = AbsorbedEnergy(collision);
            if (energy <= damageThreshold) return;

            pendingEnergy += energy;
            pendingImpulse += ImpulseOnSelf(collision);
            if (energy > strongestEnergy)
            {
                strongestEnergy = energy;
                strongestPoint = collision.GetContact(0).point;
                strongestSource = collision.gameObject;
            }

            if (queued) return;
            var service = health.Service ?? ChaosPhysicsServices.Health;
            if (service != null)
            {
                queued = true;
                service.QueueImpact(this); // Tick でまとめてダメージにする
            }
            else
            {
                ResolvePending(); // サービスが無いシーンではその場で
            }
        }

        // E = J² / (2μ)。どちらかが動かない物なら、その質量は無限大(1/m = 0)として扱う
        float AbsorbedEnergy(Collision collision)
        {
            float invSelf = InverseMass(body);
            float invOther = InverseMass(collision.rigidbody);
            float invSum = invSelf + invOther;
            if (invSum <= 0f) return 0f; // 両方とも動かない物同士(普通は起きない)

            float j = collision.impulse.magnitude; // 力積そのもの。時間で割ると1ステップ0.02秒なので50倍に増幅されてしまう
            return 0.5f * j * j * invSum;          // 1/μ = 1/m₁ + 1/m₂
        }

        // 自分が受けた力積を、自分が押される向きにそろえて返す
        // collision.impulse の向き(どちらの物から見た値か)は決まっていないので、接触点から自分の中心へ向かう向きに合わせる
        // (相手に押されて受ける力積は、自分の中へ向かう。薄い壁でも中心は表面の奥にあるので向きを取り違えない)
        static Vector3 ImpulseOnSelf(Collision collision)
        {
            var contact = collision.GetContact(0);
            Vector3 j = collision.impulse;
            Vector3 inward = contact.thisCollider.bounds.center - contact.point;
            return Vector3.Dot(j, inward) < 0f ? -j : j;
        }

        static float InverseMass(Rigidbody rb) => rb != null && !rb.isKinematic && rb.mass > 0f ? 1f / rb.mass : 0f;

        // HealthService が Tick で呼ぶ(サービスが無ければ衝突のその場で呼ぶ)。たまった衝突を1回のダメージにする
        internal void ResolvePending()
        {
            queued = false;
            float energy = pendingEnergy;
            Vector3 impulse = pendingImpulse;
            pendingEnergy = 0f;
            pendingImpulse = Vector3.zero;
            strongestEnergy = 0f;
            if (energy <= 0f || health.IsDead) return;

            float amount = instantKillEnergy > 0f && energy >= instantKillEnergy
                ? Mathf.Max(health.Current, (energy - damageThreshold) * damageScale) // 一撃で0。余りは割れ方に使うので大きい方
                : (energy - damageThreshold) * damageScale;

            health.ApplyDamage(new DamageInfo
            {
                amount = amount,
                point = strongestPoint,
                source = strongestSource,
                energy = energy,
                impulse = impulse,
            });
            strongestSource = null;
        }
    }
}
