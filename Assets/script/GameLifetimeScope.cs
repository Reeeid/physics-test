using VContainer;
using VContainer.Unity;
using ChaosHotel.Physics;

// シーンに1つ置く。ゲーム全体で共有するサービスを登録し、シーン内のBreakable・StructuralMember・Healthに注入する
// 登録と注入の中身はパッケージ側(ChaosHotel.Physics の RegisterChaosPhysics)にまとめてある
public class GameLifetimeScope : LifetimeScope
{
    [UnityEngine.Tooltip("全体の調整値(処理の予算・破片の上限・崩れる間合い)。空なら既定値")]
    [UnityEngine.SerializeField] ChaosPhysicsSettings physicsSettings;

    protected override void Configure(IContainerBuilder builder)
    {
        builder.RegisterChaosPhysics(physicsSettings);
    }
}
