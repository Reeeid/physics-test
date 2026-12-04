using UnityEngine;
using VContainer;
using ChaosHotel.Physics.Damage;
using ChaosHotel.Physics.Fracture;
using ChaosHotel.Physics.Structure;

namespace ChaosHotel.Physics
{
    // 共有のサービスを static に参照できる場所
    //
    // サービスは本来 VContainer が [Inject] Construct(...) で渡す。ただし起動時にシーンへ注入するだけなので、
    // 実行中に Instantiate した物や、起動時に非アクティブだった物には渡らない。
    // そういう物(Breakable / StructuralMember / Health)は、Start などでここから拾う。
    //
    // RegisterChaosPhysics() で作ったコンテナが組み上がった時にセットし、そのスコープが破棄された時に空にする。
    // スコープが無いシーンでは全部 null のまま(Breakable はその場で割れ、StructuralMember は警告を出す。今まで通り)
    public static class ChaosPhysicsServices
    {
        public static FractureService Fracture { get; private set; }
        public static StructureService Structure { get; private set; }
        public static HealthService Health { get; private set; }

        public static bool IsAvailable => owner != null;

        static IObjectResolver owner; // セットしたコンテナ。別のスコープの破棄で消してしまわないよう、持ち主を覚えておく

        internal static void Set(IObjectResolver resolver)
        {
            owner = resolver;
            Fracture = resolver.Resolve<FractureService>();
            Structure = resolver.Resolve<StructureService>();
            Health = resolver.Resolve<HealthService>();
        }

        internal static void Clear(IObjectResolver resolver)
        {
            if (owner != resolver) return; // 後から別のスコープがセットし直していた
            ResetStatics();
        }

        // ドメインをリロードしない設定(Enter Play Mode Options)では、前回の Play で破棄したスコープのサービスが残りうるので、
        // Play の開始時に必ず空にする
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            owner = null;
            Fracture = null;
            Structure = null;
            Health = null;
        }
    }
}
