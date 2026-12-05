using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 破片の当たり判定(凸MeshCollider)の下ごしらえ(cook)を、ワーカースレッドで並列に済ませておく
    //
    // MeshCollider.sharedMesh にメッシュを入れると、Unity はその場(メインスレッド)で凸包を計算して物理エンジン用の形に変換する。
    // 破片が数十個まとめて生まれると、これがメインスレッドで連続して走り、処理落ちの大きな原因になる。
    // Physics.BakeMesh はこの変換だけを先にやっておける(結果はメッシュごとに Unity が覚えておく)ので、ジョブで並列に済ませ、
    // 入れ替えのフレームでは「下ごしらえ済みのメッシュを入れるだけ」にする。
    //
    // 注意: 後で MeshCollider に入れる時の convex と cookingOptions が、下ごしらえの時と同じでないと再計算になる(→ Options)
    internal static class ColliderBaker
    {
        // MeshCollider の既定と同じ組み合わせ。FragmentFactory も破片のコライダーにこれを設定する
        public const MeshColliderCookingOptions Options =
            MeshColliderCookingOptions.CookForFasterSimulation |
            MeshColliderCookingOptions.EnableMeshCleaning |
            MeshColliderCookingOptions.WeldColocatedVertices |
            MeshColliderCookingOptions.UseFastMidphase;

        // Physics.BakeMesh は Burst では呼べない(Unity 本体の関数)ので、普通のジョブにする
        struct BakeConvexJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<EntityId> meshIds; // Unity 6.4 からオブジェクトの識別は int ではなく EntityId

            public void Execute(int index)
            {
                UnityEngine.Physics.BakeMesh(meshIds[index], true, Options); // 名前空間 ChaosHotel.Physics と区別するため完全名で書く
            }
        }

        // meshes の下ごしらえを始める。終わるまで meshes を書き換えたり破棄したりしてはいけない
        // 返した ids は、ハンドルの完了後に呼び出し側で Dispose する
        public static JobHandle Schedule(IReadOnlyList<Mesh> meshes, out NativeArray<EntityId> ids)
        {
            ids = new NativeArray<EntityId>(meshes.Count, Allocator.Persistent);
            for (int i = 0; i < meshes.Count; i++) ids[i] = meshes[i].GetEntityId();

            var handle = new BakeConvexJob { meshIds = ids }.Schedule(meshes.Count, 1);
            JobHandle.ScheduleBatchedJobs(); // すぐにワーカースレッドで走り始めさせる
            return handle;
        }
    }
}
