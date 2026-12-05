using UnityEngine;

namespace ChaosHotel.Physics
{
    // シーン全体の調整値(処理の重さの予算・破片の上限・建物の崩れ方の間合い)
    // 素材ごとの値は FractureMaterialProfile、部品ごとの値は各コンポーネントの Inspector。ここはそのどちらでもない全体の値
    //
    // 使い方: Assets > Create > Chaos Hotel > Physics Settings でアセットを作り、LifetimeScope から渡す
    //   builder.RegisterChaosPhysics(settings);   // 渡さなければ既定値(Default)
    [CreateAssetMenu(menuName = "Chaos Hotel/Physics Settings", fileName = "ChaosPhysicsSettings")]
    public class ChaosPhysicsSettings : ScriptableObject
    {
        [Header("破壊の処理の予算(1フレームあたり)")]
        [Tooltip("1フレームに割り始めてよい件数の上限(連鎖崩壊で一度に大量に壊れても、数フレームに分ける)")]
        [Min(1)] public int maxBreaksPerFrame = 20;
        [Tooltip("割り始める(ジョブの入力を用意して投げる)のに使ってよい時間(ms)。最低1件は始める")]
        [Min(0f)] public float startBudgetMs = 2f;
        [Tooltip("割れる途中の物を進める(Mesh を作る・破片と入れ替える)のに使ってよい時間(ms)。最低1段階は進める")]
        [Min(0f)] public float stepBudgetMs = 2f;

        [Header("破片")]
        [Tooltip("シーンに残せる破片の数。超えたら古い順に消す(当たり判定と描画の重さの上限)")]
        [Min(1)] public int maxDebris = 500;
        [Tooltip("欠ける時に切り直す範囲(欠ける半径の何倍か)。これより遠い凸の塊は前回の形のまま使う。小さいほど軽いが、穴の縁の形が粗くなりうる。0 なら毎回全体を切り直す")]
        [Min(0f)] public float localSliceScale = 3f;

        [Header("建物の構造")]
        [Tooltip("支えを失ってから落ちるまで(きしむ時間)の最短(秒)。落ちる時間をばらつかせ、崩壊が波のように広がって見えるようにする")]
        [Min(0f)] public float minFallDelay = 0.15f;
        [Tooltip("支えを失ってから落ちるまでの最長(秒)")]
        [Min(0f)] public float maxFallDelay = 0.45f;

        static ChaosPhysicsSettings defaultInstance;

        // アセットを渡さなかった時に使う既定値(実行中に1つだけ作る。アセットとしては保存しない)
        public static ChaosPhysicsSettings Default
        {
            get
            {
                if (defaultInstance == null)
                {
                    defaultInstance = CreateInstance<ChaosPhysicsSettings>();
                    defaultInstance.name = "ChaosPhysicsSettings (Default)";
                    defaultInstance.hideFlags = HideFlags.DontSave;
                }
                return defaultInstance;
            }
        }
    }
}
