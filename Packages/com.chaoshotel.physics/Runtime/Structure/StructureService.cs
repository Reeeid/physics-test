using System.Collections.Generic;
using UnityEngine;
using VContainer.Unity;

namespace ChaosHotel.Physics.Structure
{
    // 建物の支えのグラフ(StructureGraph)を管理して、グラフが変わったフレームだけ計算し直す
    //
    //   1. 部材が登録されたら、触れている部材・地面を探して辺を張る(次のTickでまとめて)
    //   2. 部材が消えた・外れたら、地面からたどり直す
    //   3. 支えが無くなった部材は、少しきしんでから落ちる(落ちる時間をばらつかせ、崩壊が波のように広がって見えるように)
    //
    // 詳しくは docs/physics/04_structure_graph.md
    public class StructureService : ITickable
    {
        const float MinFallDelay = 0.15f; // 支えを失ってから落ちるまで(きしむ時間)
        const float MaxFallDelay = 0.45f;

        public static bool DebugLog = false; // 落ちた理由をConsoleに出す(調整中だけtrueに)

        // ドメインをリロードしない設定(Enter Play Mode Options)では static が前回の Play から残るので、Play の開始時に既定値へ戻す
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            DebugLog = false;
        }

        readonly StructureGraph graph = new StructureGraph();
        readonly List<StructuralMember> pendingDiscovery = new List<StructuralMember>();
        readonly List<(StructuralMember member, float time)> falling = new List<(StructuralMember, float)>();
        bool dirty;

        public IReadOnlyList<StructureGraph.Node> Nodes => graph.Nodes;

        public void Register(StructuralMember member)
        {
            if (member.node != null) return;
            member.node = graph.Add(member, member.WorldBounds);
            pendingDiscovery.Add(member); // 繋がりの検出は次のTickでまとめて行う(全部の部材の登録が終わってから)
            dirty = true;
        }

        public void Unregister(StructuralMember member)
        {
            if (member.node == null) return;
            graph.Remove(member.node);
            member.node = null;
            pendingDiscovery.Remove(member);
            dirty = true; // 支えが1つ減った → 次のTickでたどり直す
        }

        public void Tick()
        {
            if (pendingDiscovery.Count > 0)
            {
                foreach (var member in pendingDiscovery)
                    if (member != null && member.node != null) graph.Discover(member.node); // 全レイヤーを調べる
                pendingDiscovery.Clear();
            }

            ProcessFalling();

            if (!dirty) return;
            dirty = false;

            graph.Solve();
            foreach (var n in graph.Nodes)
            {
                if (!n.ShouldFall || n.member.fallScheduled) continue;

                if (DebugLog) Debug.Log($"[Structure] {(n.IsSupported ? "支えを失った" : "支え無し")} {n.member.name}", n.member);
                n.member.fallScheduled = true;
                falling.Add((n.member, Time.time + Random.Range(MinFallDelay, MaxFallDelay)));
            }
        }

        // きしみ時間が終わった部材を落とす
        void ProcessFalling()
        {
            for (int i = falling.Count - 1; i >= 0; i--)
            {
                var (member, time) = falling[i];
                if (member == null) { falling.RemoveAt(i); continue; } // 先に壊れて消えた
                if (Time.time < time) continue;

                falling.RemoveAt(i);
                member.Detach(); // ここでUnregisterされ、次のTickでその上の部材もたどり直される
            }
        }
    }
}
