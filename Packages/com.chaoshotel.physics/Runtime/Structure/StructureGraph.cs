using System.Collections.Generic;
using UnityEngine;

namespace ChaosHotel.Physics.Structure
{
    // 建物の「何が何を支えているか」のグラフ。ゲーム中(StructureService)とエディタのつながり表示の両方で使う
    //
    //   頂点 = 部材(StructuralMember)、辺 = 触れ合っている部材同士
    //   ・載っている(bearing): 上の部材が下の部材の上に載っている
    //   ・横(lateral): 横から接している/めり込んでいる(壁に差した梁、隣の床板など)
    //
    // 判定(荷重の数値は使わない。つながりだけで決まる):
    //   1. 支えの種類: 最初に何かの上に載っていた部材(床・梁・柱・壁…)は「下からの支え」だけを数える
    //                 最初から横付けだけだった部材(バルコニーの梁など)は、横の取り付けも支えとして数える(MaxLateralHops段まで)
    //   2. 連結性:     地面(起点)から支えをたどれない部材は落ちる
    //   3. 壊れ方の大きさ(部材ごとに選ぶ):
    //                 大きく … 最初にあった支えが1つでも消えたら落ちる(梁・床。上に載っている物へ連鎖する)
    //                 小さく … 支えが全部消えた時だけ落ちる(柱・間仕切り。周りだけで止まる)
    //                 (角の柱を抜く → その柱に載っていた梁が落ちる → その梁に載っていた床が落ちる → 床に立っていた上の階の…)
    internal class StructureGraph
    {
        public const float ContactTolerance = 0.03f; // これ以下の隙間なら触れているとみなす(3cm)
        public const int MaxLateralHops = 2;         // 横付けの部材の先に、さらに横付けできる段数

        public class Node
        {
            public StructuralMember member;
            public Bounds bounds;
            public bool touchesGround;
            public bool collapseOnAnyLoss;         // 大きく壊れる部材か(支えが1つでも消えたら落ちる)
            public readonly List<Edge> edges = new List<Edge>();

            public bool modeDecided;
            public bool bearingMode;               // 下からの支えだけを数える部材か
            public int originalSupports;           // 最初にあった支えの数
            public int lateralHops = int.MaxValue; // 起点から、横の辺を何段通ってたどり着いたか(最小値)
            public bool supportLost;               // 大きく壊れる部材が、支えを1つ以上失った

            // 欠けて残った塊(元の部材を置き換えた物)用。StructureService.Replace が設定する
            public int group;                      // 同じ部材から分かれた塊の組の番号(0 = 無し)。同じ組の塊同士は辺を張らない
            public bool? presetBearingMode;        // 元の部材の支えの種類を引き継ぐ(折れた柱の上半分が、上の梁にぶら下がって残らないように)
            public int presetOriginalSupports = -1; // 元の部材の、最初にあった支えの数を引き継ぐ(折れた梁の片割れが、片側だけの支えで残らないように)

            public bool IsAnchor => touchesGround || (member != null && member.isAnchor);
            public bool IsSupported => lateralHops <= MaxLateralHops;
            public bool ShouldFall => !IsAnchor && (!IsSupported || supportLost);
        }

        public class Edge
        {
            public Node a, b;
            public bool bearing;
            public Node upper;          // bearingの時、上に載っている方
            public Vector3 contactCenter;
            public Node Other(Node self) => self == a ? b : a;
        }

        readonly List<Node> nodes = new List<Node>();
        readonly Dictionary<StructuralMember, Node> lookup = new Dictionary<StructuralMember, Node>();
        readonly Collider[] overlapBuffer = new Collider[256];
        readonly LinkedList<Node> deque = new LinkedList<Node>();

        public IReadOnlyList<Node> Nodes => nodes;

        public Node Add(StructuralMember member, Bounds bounds)
        {
            if (lookup.TryGetValue(member, out var existing)) return existing;
            var node = new Node
            {
                member = member,
                bounds = bounds,
                collapseOnAnyLoss = member.collapse == StructuralMember.CollapseScale.Large,
            };
            nodes.Add(node);
            lookup.Add(member, node);
            return node;
        }

        public void Remove(Node node)
        {
            if (!lookup.Remove(node.member)) return;
            nodes.Remove(node);
            foreach (var edge in node.edges)
                edge.Other(node).edges.Remove(edge);
            node.edges.Clear();
        }

        public void Clear()
        {
            nodes.Clear();
            lookup.Clear();
        }

        // ---- 繋がりの検出 ----

        // nodeの外形を少し広げて Physics.OverlapBox し、触れている部材と地面を探して辺を張る
        // 調べるのは全レイヤー(StructureService とエディタのつながり表示はこちらを使う)
        public void Discover(Node node) => Discover(node, ~0);

        // layerMask に含まれるレイヤーのコライダーだけを、部材・地面として調べる
        // (名前空間 ChaosHotel.Physics の中では Physics が名前空間を指してしまうので、UnityEngine.Physics と書く)
        public void Discover(Node node, LayerMask layerMask)
        {
            Bounds b = node.bounds;
            int count = UnityEngine.Physics.OverlapBoxNonAlloc(b.center, b.extents + Vector3.one * ContactTolerance, overlapBuffer,
                Quaternion.identity, layerMask, QueryTriggerInteraction.Ignore);

            for (int i = 0; i < count; i++)
            {
                var col = overlapBuffer[i];
                var otherMember = col.GetComponentInParent<StructuralMember>();
                if (otherMember == node.member) continue;

                if (otherMember != null)
                {
                    if (lookup.TryGetValue(otherMember, out var other) && !IsLinked(node, other))
                        TryLink(node, other);
                    continue;
                }

                // 部材ではない、動かない物(地面・地形など)に触れていれば、そこが支えの起点になる
                var rb = col.attachedRigidbody;
                if (rb == null || rb.isKinematic) node.touchesGround = true;
            }
        }

        static bool IsLinked(Node a, Node b)
        {
            foreach (var e in a.edges)
                if (e.Other(a) == b) return true;
            return false;
        }

        // 2つの外形(AABB)の重なり方で、載っているのか横なのかを決める
        static void TryLink(Node a, Node b)
        {
            Bounds ba = a.bounds, bb = b.bounds;
            Vector3 min = Vector3.Max(ba.min, bb.min);
            Vector3 max = Vector3.Min(ba.max, bb.max);
            Vector3 overlap = max - min; // マイナスなら隙間
            float t = ContactTolerance;
            if (overlap.x < -t || overlap.y < -t || overlap.z < -t) return;

            bool flatX = overlap.x <= t, flatY = overlap.y <= t, flatZ = overlap.z <= t;
            int flatCount = (flatX ? 1 : 0) + (flatY ? 1 : 0) + (flatZ ? 1 : 0);
            if (flatCount >= 2) return; // 辺や角だけで触れている
            // 同じ部材から欠けて分かれた塊同士はつながない(外枠の箱は重なりやすいので、折れた柱の上下が支え合ってしまう)
            if (a.group != 0 && a.group == b.group) return;

            var edge = new Edge { a = a, b = b, contactCenter = (Vector3.Min(min, max) + Vector3.Max(min, max)) * 0.5f };
            if (flatY)
            {
                edge.bearing = true; // 水平な面で接している = 上が下に載っている
                edge.upper = ba.center.y > bb.center.y ? a : b;
            }
            a.edges.Add(edge);
            b.edges.Add(edge);
        }

        // ---- 判定 ----

        // eの相手が、nの支えとして数えられるか
        static bool CountsAsSupport(Node n, Edge e)
        {
            var other = e.Other(n);
            if (e.bearing && e.upper == other) return false; // 相手は自分の上に載っている(自分が支える側)
            if (n.bearingMode) return e.bearing;             // 載る部材は、下からの支えだけ
            return true;                                     // 横付けの部材は、横・吊りも支え
        }

        public void Solve()
        {
            // 1. 支えの種類と最初の支えの数を、最初の配置で決める(以降は変えない。隣が崩れても「横でぶら下がる」ようにはならない)
            foreach (var n in nodes)
            {
                if (n.modeDecided) continue;
                n.modeDecided = true;
                if (n.presetBearingMode.HasValue)
                {
                    n.bearingMode = n.presetBearingMode.Value;
                }
                else
                {
                    n.bearingMode = false;
                    foreach (var e in n.edges)
                        if (e.bearing && e.upper == n) { n.bearingMode = true; break; }
                }
                n.originalSupports = n.presetOriginalSupports >= 0 ? n.presetOriginalSupports : CountSupports(n, false);
            }

            // 2. 起点から支えをたどる(0-1 BFS: 下から載る辺は0段、横付けの辺は1段として最短を探す)
            deque.Clear();
            foreach (var n in nodes)
            {
                n.lateralHops = int.MaxValue;
                n.supportLost = false;
                if (n.IsAnchor)
                {
                    n.lateralHops = 0;
                    deque.AddLast(n);
                }
            }
            while (deque.Count > 0)
            {
                var u = deque.First.Value;
                deque.RemoveFirst();
                foreach (var e in u.edges)
                {
                    var v = e.Other(u);
                    if (v.IsAnchor || !CountsAsSupport(v, e)) continue;

                    int cost = e.bearing ? 0 : 1;
                    int hops = u.lateralHops + cost;
                    if (hops >= v.lateralHops || hops > MaxLateralHops) continue;

                    v.lateralHops = hops;
                    if (cost == 0) deque.AddFirst(v);
                    else deque.AddLast(v);
                }
            }

            // 3. 大きく壊れる部材は、最初にあった支えが1つでも消えていたら落ちる
            foreach (var n in nodes)
            {
                if (!n.collapseOnAnyLoss || n.IsAnchor || !n.IsSupported) continue;
                if (CountSupports(n, true) < n.originalSupports) n.supportLost = true;
            }
        }

        // nの支えの数。onlySupported=trueなら、支えられている相手だけを数える
        static int CountSupports(Node n, bool onlySupported)
        {
            int count = 0;
            foreach (var e in n.edges)
            {
                if (!CountsAsSupport(n, e)) continue;
                if (onlySupported && !e.Other(n).IsSupported) continue;
                count++;
            }
            return count;
        }
    }
}
