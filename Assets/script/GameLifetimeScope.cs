using VContainer;
using VContainer.Unity;
using ChaosHotel.Physics;

// シーンに1つ置く。ゲーム全体で共有するサービスを登録し、シーン内のBreakable・StructuralMember・Healthに注入する
// 登録と注入の中身はパッケージ側(ChaosHotel.Physics の RegisterChaosPhysics)にまとめてある
public class GameLifetimeScope : LifetimeScope
{
    protected override void Configure(IContainerBuilder builder)
    {
        builder.RegisterChaosPhysics();
    }
}
