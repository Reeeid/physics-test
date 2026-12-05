using VContainer;
using VContainer.Unity;
using ChaosHotel.Physics.Damage;
using ChaosHotel.Physics.Fracture;
using ChaosHotel.Physics.Structure;

namespace ChaosHotel.Physics
{
    // このパッケージのサービスを VContainer に登録する
    //
    //   public class GameLifetimeScope : LifetimeScope
    //   {
    //       [SerializeField] ChaosPhysicsSettings settings; // 省略可(無ければ既定値)
    //       protected override void Configure(IContainerBuilder builder) => builder.RegisterChaosPhysics(settings);
    //   }
    public static class ChaosPhysicsContainerBuilderExtensions
    {
        public static void RegisterChaosPhysics(this IContainerBuilder builder, ChaosPhysicsSettings settings = null)
        {
            // 全体の調整値。サービスがコンストラクタで受け取る
            builder.RegisterInstance(settings != null ? settings : ChaosPhysicsSettings.Default);

            // ITickableとして毎フレーム動かしつつ、各コンポーネントからも参照できるよう自分の型でも登録する
            builder.RegisterEntryPoint<FractureService>().AsSelf();
            builder.RegisterEntryPoint<StructureService>().AsSelf();
            builder.RegisterEntryPoint<HealthService>().AsSelf();

            builder.RegisterBuildCallback(resolver =>
            {
                // 実行中に生まれる物が拾えるよう、static な参照にもセットする(→ ChaosPhysicsServices)
                ChaosPhysicsServices.Set(resolver);

                // シーンに最初から置いてあるコンポーネントにサービスを渡す
                // (割れて後から生まれる破片のBreakableには、親のBreakableが渡す)
                foreach (var breakable in UnityEngine.Object.FindObjectsByType<Breakable>())
                    resolver.Inject(breakable);
                foreach (var member in UnityEngine.Object.FindObjectsByType<StructuralMember>())
                    resolver.Inject(member);
                foreach (var health in UnityEngine.Object.FindObjectsByType<Health>()) // Breakableの付いていない物(プレイヤー・客など)の体力
                    resolver.Inject(health);
            });

            // スコープが破棄されたら(シーンを抜けた等)、破棄済みのサービスを拾わないよう static な参照を空にする
            builder.RegisterDisposeCallback(resolver => ChaosPhysicsServices.Clear(resolver));
        }
    }
}
