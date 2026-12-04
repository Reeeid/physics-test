using UnityEditor;
using UnityEngine;
using ChaosHotel.Physics.Structure;

namespace ChaosHotel.Physics.Editor
{
    // エディタ上で、建物の支えのつながりを表示する(Playしなくても、置いたその場で確認できる)
    // メニュー Chaos Hotel > 構造のつながりを表示 で切り替え
    //
    //   水色 = 起点(地面に触れている/isAnchor)
    //   緑   = 小さく壊れる部材   紫 = 大きく壊れる部材(支えが1つでも消えたら落ちる)
    //   黄   = 横からの取り付けで支えられている   赤 = 支えが無い(Playすると落ちる)
    //   青線 = 載っている   黄線 = 横で接している
    //
    // 部材を動かす・追加する・消すたびに、自動で計算し直す
    [InitializeOnLoad]
    public static class StructurePreview
    {
        const string MenuPath = "Chaos Hotel/構造のつながりを表示";
        const string PrefKey = "ChaosHotel.StructurePreview";
        const double RebuildInterval = 0.2; // 連続して動かしている間は、この間隔でまとめて計算する

        static readonly StructureGraph graph = new StructureGraph();
        static bool enabled;
        static bool dirty = true;
        static double lastRebuild;
        static int unsupportedCount;

        static StructurePreview()
        {
            enabled = EditorPrefs.GetBool(PrefKey, false);
            SceneView.duringSceneGui += OnSceneGUI;
            EditorApplication.update += OnUpdate;
            EditorApplication.hierarchyChanged += MarkDirty;
            ObjectChangeEvents.changesPublished += (ref ObjectChangeEventStream _) => MarkDirty();
            EditorApplication.playModeStateChanged += _ => MarkDirty();
        }

        [MenuItem(MenuPath)]
        static void Toggle()
        {
            enabled = !enabled;
            EditorPrefs.SetBool(PrefKey, enabled);
            MarkDirty();
            SceneView.RepaintAll();
        }

        [MenuItem(MenuPath, true)]
        static bool ToggleValidate()
        {
            Menu.SetChecked(MenuPath, enabled);
            return true;
        }

        static void MarkDirty() => dirty = true;

        static void OnUpdate()
        {
            if (!enabled || !dirty || EditorApplication.isPlayingOrWillChangePlaymode) return;
            if (EditorApplication.timeSinceStartup - lastRebuild < RebuildInterval) return;

            dirty = false;
            lastRebuild = EditorApplication.timeSinceStartup;
            Rebuild();
            SceneView.RepaintAll();
        }

        static void Rebuild()
        {
            graph.Clear();
            UnityEngine.Physics.SyncTransforms(); // 動かした直後のコライダー位置を物理の検索に反映する(名前空間 ChaosHotel.Physics と区別するため完全な名前で書く)

            var members = Object.FindObjectsByType<StructuralMember>();
            foreach (var m in members)
                graph.Add(m, StructuralMember.ComputeBounds(m.gameObject));
            foreach (var n in graph.Nodes)
                graph.Discover(n); // 全レイヤーを調べる(ゲーム中の StructureService と同じ)
            graph.Solve();

            unsupportedCount = 0;
            foreach (var n in graph.Nodes)
                if (n.ShouldFall) unsupportedCount++;
        }

        static void OnSceneGUI(SceneView view)
        {
            // Play中は、各部材のOnDrawGizmosがゲーム中のグラフを描く
            if (!enabled || EditorApplication.isPlaying) return;

            foreach (var n in graph.Nodes)
            {
                if (n.member == null) { dirty = true; continue; }

                Handles.color = StructureGizmos.NodeColor(n);
                Handles.DrawWireCube(n.bounds.center, n.bounds.size * 1.01f);
                if (n.ShouldFall)
                    Handles.Label(n.bounds.center, "支え無し", EditorStyles.boldLabel);

                foreach (var e in n.edges)
                {
                    if (e.a != n) continue;
                    Handles.color = e.bearing ? StructureGizmos.BearingLine : StructureGizmos.LateralLine;
                    Handles.DrawLine(e.a.bounds.center, e.contactCenter);
                    Handles.DrawLine(e.contactCenter, e.b.bounds.center);
                }
            }

            Handles.BeginGUI();
            var style = new GUIStyle(EditorStyles.helpBox) { fontSize = 12 };
            string text = unsupportedCount > 0
                ? $"構造: 部材 {graph.Nodes.Count} / 支え無し {unsupportedCount}(赤)"
                : $"構造: 部材 {graph.Nodes.Count} / すべて支えあり";
            GUI.Label(new Rect(10, 10, 320, 24), text, style);
            GUI.Label(new Rect(10, 36, 320, 24), "水:地面  緑:小さく壊れる  紫:大きく壊れる  黄:横付け  赤:落ちる", style);
            Handles.EndGUI();
        }
    }
}
