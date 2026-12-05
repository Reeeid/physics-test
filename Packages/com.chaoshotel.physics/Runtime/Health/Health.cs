using System;
using UnityEngine;
using VContainer;

namespace ChaosHotel.Physics.Damage
{
    // ダメージ1回分の情報
    // 体力の単位はエネルギー(J)。ImpactDamage は衝突で吸収したエネルギーをそのままダメージにする
    public struct DamageInfo
    {
        public float amount;       // 減らす体力(J)
        public Vector3 point;      // ダメージを受けた位置(壊れる時の割れ始めの点などに使う)
        public GameObject source;  // ぶつかってきた物(無ければnull)
        public float energy;       // 元になった衝突のエネルギー(J)。衝突以外のダメージは 0
        public Vector3 impulse;    // 元になった衝突の力積(N·s)。ダメージを受けた物が押される向き(相手から自分の中へ)。衝突以外は zero
                                   // 割れる物は、止まっていた物(壁・柱)の欠けた破片をこの向きに押し出すのに使う(弾が押し込んだ分だけ抜けていく)
        public float overkill;     // 体力を 0 にした時の、使い切れずに余ったダメージ(J)。ApplyDamage がイベントを呼ぶ前に入れる
                                   // 割れる物はこれで破片の数と飛ぶ勢いを決める(強く当たるほど細かく、勢いよく割れる)
    }

    // 体力。物・客・プレイヤーで共通に使う
    // 体力が減る原因(衝撃・爆発・攻撃など)や、0になった時に何が起きるか(割れる・気絶する等)は他のコンポーネントが決める
    //   ・減らす側: ImpactDamage(衝突)など → ApplyDamage を呼ぶ
    //   ・0になった時: Died イベントを受け取る(Breakableなら割れる)
    // 最後にダメージを受けてから regenDelay 秒たつと、毎秒 regenPerSecond ずつ自然回復する(処理はHealthServiceがまとめて行う)
    // 単位はエネルギー(J)。割れる物(Breakable)は、素材の靭性と大きさから満タンの値を自動で決める
    [DisallowMultipleComponent]
    public class Health : MonoBehaviour
    {
        [Tooltip("最大体力(J)。Breakable の autoHealth が有効なら、割れる時に必要なエネルギーで上書きされる")]
        public float maxHealth = 3f;
        [Tooltip("1秒あたりの自然回復量。0なら回復しない")]
        public float regenPerSecond = 0.2f;
        [Tooltip("最後にダメージを受けてから、回復が始まるまでの秒数")]
        public float regenDelay = 5f;

        public float Current { get; private set; }
        public float Ratio => maxHealth > 0f ? Current / maxHealth : 0f;
        public bool IsDead { get; private set; }
        public float LastDamageTime { get; private set; } = float.NegativeInfinity;
        public HealthService Service => service;

        public event Action<Health, DamageInfo> Damaged;
        public event Action<Health, DamageInfo> Died;
        // どの Health がダメージを受けても呼ばれる(HUD のヒットマーカーなど、全体を見たい側が使う)
        public static event Action<Health, DamageInfo> AnyDamaged;

        // ドメインをリロードしない設定(Enter Play Mode Options)では static が前回の Play から残るので、Play の開始時に空にする
        // (前回の Play で登録したまま消え損ねた購読者が、破棄済みの物を触って例外を出さないように)
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            AnyDamaged = null;
        }

        // 回復が必要な状態か(HealthServiceが回復させる対象かどうか)
        internal bool NeedsRegen => !IsDead && regenPerSecond > 0f && Current < maxHealth;

        HealthService service;

        // VContainerが呼ぶ。後から生まれた物(破片など)には、親が自分のサービスを渡して呼ぶ
        [Inject]
        public void Construct(HealthService healthService)
        {
            service = healthService;
            service?.Track(this);
        }

        void Awake()
        {
            Current = maxHealth;
        }

        // [Inject] で渡されていない時(実行中に Instantiate した物、起動時に非アクティブだった物など)は、
        // ChaosPhysicsServices から拾う。スコープが無いシーンでは null のままで、自然回復しないだけ(今まで通り)
        void Start()
        {
            if (service == null && ChaosPhysicsServices.Health != null)
                Construct(ChaosPhysicsServices.Health);
        }

        void OnDestroy()
        {
            service?.Untrack(this);
        }

        // maxHealthなどを書き換えた後や、1日の切り替わりなどで全回復させる
        public void ResetToFull()
        {
            IsDead = false;
            Current = maxHealth;
            service?.Untrack(this);
        }

        public void ApplyDamage(DamageInfo info)
        {
            if (IsDead || info.amount <= 0f) return;

            // 余り(overkill)は全てのイベントの前に入れる(Damaged を受ける HUD などからも見えるように)
            info.overkill = Mathf.Max(0f, info.amount - Current);
            Current = Mathf.Max(0f, Current - info.amount);
            LastDamageTime = Time.time;
            Damaged?.Invoke(this, info);
            AnyDamaged?.Invoke(this, info);

            if (Current <= 0f)
            {
                IsDead = true;
                service?.Untrack(this);
                Died?.Invoke(this, info);
            }
            else
            {
                service?.Track(this); // 減ったので回復の対象にする
            }
        }

        public void Heal(float amount)
        {
            if (IsDead || amount <= 0f) return;
            Current = Mathf.Min(maxHealth, Current + amount);
        }
    }
}
