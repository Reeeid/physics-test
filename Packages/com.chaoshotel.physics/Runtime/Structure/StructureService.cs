using System.Collections.Generic;
using Unity.Profiling;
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
        readonly ChaosPhysicsSettings settings; // 支えを失ってから落ちるまで(きしむ時間)の幅など

        [VContainer.Inject]
        public StructureService(ChaosPhysicsSettings settings) => this.settings = settings != null ? settings : ChaosPhysicsSettings.Default;
        public StructureService() : this(null) { }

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

        internal IReadOnlyList<StructureGraph.Node> Nodes => graph.Nodes;

        internal void Register(StructuralMember member)
        {
            if (member.node != null) return;
            member.node = graph.Add(member, member.WorldBounds);
            pendingDiscovery.Add(member); // 繋がりの検出は次のTickでまとめて行う(全部の部材の登録が終わってから)
            dirty = true;
        }

        int nextGroup;

        // 欠ける壊れ方で、元の部材が「残った塊」に置き換わった(同じフレームで外して足す。間に支えを失った判定が挟まらないように)
        //   ・塊は元の部材の支えの種類(下から載る / 横付け)を引き継ぐ。地面に立っていた部材も「下から載る」扱いにする
        //     → 折れた柱の上半分は、下に何も無いので落ちる(上の梁にぶら下がって残らない)
        //   ・最初にあった支えの数も引き継ぐ → 両端で支えられていた梁が折れると、片側だけに載った片割れは落ちる
        //   ・同じ部材から分かれた塊同士はつながない
        // 塊のつながりの検出は、他の新しい部材と同じく次の Tick でまとめて行う
        internal void Replace(StructuralMember original, IReadOnlyList<StructuralMember> parts)
        {
            var old = original.node;
            bool inherit = old != null && old.modeDecided;
            bool bearing = old != null && (old.bearingMode || old.touchesGround);
            int originalSupports = old != null ? old.originalSupports : -1;
            int group = ++nextGroup;

            Unregister(original);
            foreach (var part in parts)
            {
                Register(part);
                part.node.group = group;
                if (inherit)
                {
                    part.node.presetBearingMode = bearing;
                    part.node.presetOriginalSupports = originalSupports;
                }
            }
        }

        internal void Unregister(StructuralMember member)
        {
            if (member.node == null) return;
            graph.Remove(member.node);
            member.node = null;
            pendingDiscovery.Remove(member);
            dirty = true; // 支えが1つ減った → 次のTickでたどり直す
        }

        // 1回の計算で支えを失った部材をまとめて知らせる(連鎖して崩れる時は、柱1本で何十個も一度に来る)
        //   カメラの揺れ・崩落の音の大きさなどを、崩れた量で決めたい時に使う。リストは次の計算で使い回すので、取っておくならコピーする
        public event System.Action<IReadOnlyList<StructuralMember>> SupportLost;
        readonly List<StructuralMember> lostThisTick = new List<StructuralMember>();

        static readonly ProfilerMarker DiscoverMarker = new ProfilerMarker("Chaos.Structure.Discover");
        static readonly ProfilerMarker SolveMarker = new ProfilerMarker("Chaos.Structure.Solve");

        public void Tick()
        {
            if (pendingDiscovery.Count > 0)
            {
                using var _ = DiscoverMarker.Auto();
                foreach (var member in pendingDiscovery)
                    if (member != null && member.node != null) graph.Discover(member.node); // 全レイヤーを調べる
                pendingDiscovery.Clear();
            }

            ProcessFalling();

            if (!dirty) return;
            dirty = false;

            using (SolveMarker.Auto()) graph.Solve();
            lostThisTick.Clear();
            foreach (var n in graph.Nodes)
            {
                if (!n.ShouldFall || n.member.fallScheduled) continue;

                if (DebugLog) Debug.Log($"[Structure] {(n.IsSupported ? "支えを失った" : "支え無し")} {n.member.name}", n.member);
                n.member.fallScheduled = true;
                falling.Add((n.member, Time.time + Random.Range(settings.minFallDelay, Mathf.Max(settings.minFallDelay, settings.maxFallDelay))));
                lostThisTick.Add(n.member);
            }
            if (lostThisTick.Count > 0)
            {
                foreach (var member in lostThisTick) member.NotifySupportLost();
                try { SupportLost?.Invoke(lostThisTick); } catch (System.Exception e) { Debug.LogException(e); }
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
