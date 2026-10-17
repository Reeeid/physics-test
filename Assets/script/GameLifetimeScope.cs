using UnityEngine;
using VContainer;
using VContainer.Unity;

// シーンに1つ置く。ゲーム全体で共有するサービスを登録し、シーン内のBreakable・StructuralMember・Healthに注入する
public class GameLifetimeScope : LifetimeScope
{
    protected override void Configure(IContainerBuilder builder)
    {
        // ITickableとして毎フレーム動かしつつ、各コンポーネントからも参照できるよう自分の型でも登録する
        builder.RegisterEntryPoint<FractureService>().AsSelf();
        builder.RegisterEntryPoint<StructureService>().AsSelf();
        builder.RegisterEntryPoint<HealthService>().AsSelf();

        // シーンに最初から置いてあるコンポーネントにサービスを渡す
        // (割れて後から生まれる破片のBreakableには、親のBreakableが渡す)
        builder.RegisterBuildCallback(resolver =>
        {
            foreach (var breakable in FindObjectsByType<Breakable>())
                resolver.Inject(breakable);
            foreach (var member in FindObjectsByType<StructuralMember>())
                resolver.Inject(member);
            foreach (var health in FindObjectsByType<Health>()) // Breakableの付いていない物(プレイヤー・客など)の体力
                resolver.Inject(health);
        });
    }
}
