using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using ChaosHotel.Physics.Damage;
using ChaosHotel.Physics.Fracture;
using ChaosHotel.Physics.Grab;
using ChaosHotel.Physics.Samples;

// 開いているシーンに、破壊の検証用の一式を追加する: メニュー Chaos Hotel > 破壊テスト一式をシーンに追加
//
// 奥(z = 10〜36)に地面の板を継ぎ足し、素材(木・石・ガラス・壁紙の壁)× 大きさ・形の組み合わせを並べて、それぞれに文字ラベルを付ける。
// 画面左上の表示(FractureDebugOverlay)で、フレーム時間の最大値と、順番待ち・割れる途中・破片の数を見られる。
// プレイヤー・LifetimeScope・連鎖崩壊用のホテル棟は、シーンに無い時だけ作る(SampleScene には最初からある)。
//
// 追加した物はすべてルートの「FractureTestArea」の下にまとめる。もう一度実行すると、それを消してから作り直す。
// シーンの保存はしない(変更の印が付くので、確認してから保存する)
//
// 切り口が見分けやすいよう、素材ごとに断面用のマテリアル(interiorMaterial)を付けたプロファイルを作って使う。
// 作ったマテリアルとプロファイルは Assets/Tests/FractureTest/ に置く(何度作り直しても同じアセットを上書きする)
public static class FractureTestSceneBuilder
{
    const string RootName = "FractureTestArea";
    const string AssetDir = "Assets/Tests/FractureTest";
    const float AreaStartZ = 10f; // SampleScene の地面(20m 四方の Plane)の奥の端から継ぎ足す

    // 並べる物の形
    struct Item
    {
        public string shape;
        public Vector3 size;
        public bool dynamic;   // Rigidbody を付けて動く(掴める)物にするか。false は壁・柱のように固定
        public int fragments;
    }

    static readonly Item[] Shapes =
    {
        new Item { shape = "cube",   size = new Vector3(0.3f, 0.3f, 0.3f),  dynamic = true,  fragments = 4 },
        new Item { shape = "cube",   size = new Vector3(0.6f, 0.6f, 0.6f),  dynamic = true,  fragments = 6 },
        new Item { shape = "cube",   size = new Vector3(1f, 1f, 1f),        dynamic = true,  fragments = 8 },
        new Item { shape = "plank",  size = new Vector3(2f, 0.1f, 0.4f),    dynamic = true,  fragments = 8 },
        new Item { shape = "pillar", size = new Vector3(0.3f, 2.5f, 0.3f),  dynamic = false, fragments = 8 },
        new Item { shape = "wall",   size = new Vector3(2f, 2f, 0.15f),     dynamic = false, fragments = 12 },
    };

    static readonly Item[] GlassShapes =
    {
        new Item { shape = "pane",   size = new Vector3(1f, 1f, 0.02f),     dynamic = false, fragments = 8 },
        new Item { shape = "pane",   size = new Vector3(2f, 1.5f, 0.03f),   dynamic = false, fragments = 12 },
        new Item { shape = "pane",   size = new Vector3(0.6f, 0.6f, 0.02f), dynamic = true,  fragments = 6 },
        new Item { shape = "cube",   size = new Vector3(0.3f, 0.3f, 0.3f),  dynamic = true,  fragments = 6 },
    };

    static readonly Item[] WallpaperShapes =
    {
        new Item { shape = "wall",   size = new Vector3(3f, 2.5f, 0.2f),    dynamic = false, fragments = 14 },
        new Item { shape = "cube",   size = new Vector3(1f, 1f, 1f),        dynamic = true,  fragments = 8 },
    };

    [MenuItem("Chaos Hotel/破壊テスト一式をシーンに追加")]
    public static void Build()
    {
        System.IO.Directory.CreateDirectory(AssetDir);

        // 素材のマテリアル(外側・断面)とプロファイル
        var woodOuter = LitMaterial("Wood", new Color(0.55f, 0.38f, 0.22f));
        var woodInner = LitMaterial("Wood_Interior", new Color(0.86f, 0.72f, 0.5f));   // 割れたばかりの明るい木の生地
        var stoneOuter = LitMaterial("Stone", new Color(0.45f, 0.45f, 0.47f));
        var stoneInner = LitMaterial("Stone_Interior", new Color(0.7f, 0.68f, 0.62f)); // 中の明るい石
        var glassOuter = LitMaterial("Glass", new Color(0.7f, 0.85f, 1f, 0.35f), transparent: true);
        var paperOuter = LitMaterial("Wallpaper", new Color(0.62f, 0.78f, 0.66f));     // 壁紙(外側)
        var concreteInner = LitMaterial("Concrete_Interior", new Color(0.6f, 0.6f, 0.58f)); // 壁紙の下のコンクリート
        var groundMat = LitMaterial("Ground", new Color(0.3f, 0.32f, 0.3f));

        var wood = Profile("Wood", Breakable.FragmentMaterial.Wood, woodInner);
        var stone = Profile("Stone", Breakable.FragmentMaterial.Stone, stoneInner);
        var glass = Profile("Glass", Breakable.FragmentMaterial.Glass, null);
        var wallpaper = Profile("WallpaperConcrete", Breakable.FragmentMaterial.Stone, concreteInner);

        var scene = SceneManager.GetActiveScene();

        // 前に追加した一式は消して作り直す(Undo できるように)
        foreach (var old in scene.GetRootGameObjects())
            if (old.name == RootName) Undo.DestroyObjectImmediate(old);

        var area = new GameObject(RootName).transform;
        Undo.RegisterCreatedObjectUndo(area.gameObject, "Add Fracture Test Area");

        // 地面の板(Rigidbody なし = 動かない物)。上面を y=0 にして、既存の地面と高さを揃える
        var ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ground.name = "TestGround";
        ground.transform.SetParent(area, false);
        ground.transform.position = new Vector3(0f, -0.5f, AreaStartZ + 13f);
        ground.transform.localScale = new Vector3(26f, 1f, 26f);
        ground.GetComponent<Renderer>().sharedMaterial = groundMat;

        new GameObject("FractureDebugOverlay", typeof(FractureDebugOverlay)).transform.SetParent(area, false);

        // シーンに無い時だけ作る
        if (Object.FindAnyObjectByType<GameLifetimeScope>() == null)
            new GameObject("GameLifetimeScope", typeof(GameLifetimeScope)).transform.SetParent(area, false);
        if (Object.FindAnyObjectByType<PlayerController>() == null)
            BuildPlayer(area, new Vector3(0f, 1.2f, AreaStartZ + 1f));
        if (Object.FindAnyObjectByType<HotelBlockBuilder>() == null)
        {
            // 連鎖崩壊の負荷を見るホテル棟(サンプルの生成をそのまま使う。Build は ContextMenu 用の非公開メソッドなので反射で呼ぶ)
            var hotel = new GameObject("HotelBlock (chain collapse test)");
            hotel.transform.SetParent(area, false);
            hotel.transform.position = new Vector3(0f, 0f, AreaStartZ + 30f);
            var builder = hotel.AddComponent<HotelBlockBuilder>();
            typeof(HotelBlockBuilder).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(builder, null);
        }

        // 素材ごとに1列。手前から 木 → 石 → ガラス → 壁紙の壁
        BuildRow(area, "WOOD", wood, woodOuter, Shapes, z: AreaStartZ + 4f);
        BuildRow(area, "STONE", stone, stoneOuter, Shapes, z: AreaStartZ + 9f);
        BuildRow(area, "GLASS", glass, glassOuter, GlassShapes, z: AreaStartZ + 14f);
        BuildRow(area, "WALLPAPER/CONCRETE", wallpaper, paperOuter, WallpaperShapes, z: AreaStartZ + 19f);

        EditorSceneManager.MarkSceneDirty(scene);
        AssetDatabase.SaveAssets();
        Debug.Log($"破壊テスト一式を {scene.name} に追加しました(奥の z={AreaStartZ}〜)。シーンはまだ保存していません");
    }

    // プレイヤー: カプセル(移動・左右の向き)+ 子のカメラ(上下の視点・掴む・撃つ・照準)
    static void BuildPlayer(Transform parent, Vector3 position)
    {
        var player = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        player.name = "Player";
        player.transform.SetParent(parent, false);
        player.transform.position = position;
        player.AddComponent<PlayerController>(); // Rigidbody は RequireComponent で付く

        var camGo = new GameObject("Main Camera");
        camGo.tag = "MainCamera";
        camGo.transform.SetParent(player.transform, false);
        camGo.transform.localPosition = new Vector3(0f, 0.6f, 0f);
        camGo.AddComponent<Camera>();      // Grabber は Camera が先に付いている必要がある
        camGo.AddComponent<AudioListener>();
        camGo.AddComponent<CameraLook>();
        camGo.AddComponent<Grabber>();
        camGo.AddComponent<GrabberMouseInput>();
        camGo.AddComponent<TestShooter>();
        camGo.AddComponent<Crosshair>();
    }

    static void BuildRow(Transform area, string material, FractureMaterialProfile profile, Material renderMat, Item[] items, float z)
    {
        var row = new GameObject($"Row_{material}").transform;
        row.SetParent(area, false);
        row.position = new Vector3(0f, 0f, z);

        const float spacing = 0.8f; // 物と物の隙間
        float width = 0f;
        foreach (var item in items) width += item.size.x + spacing;
        float x = -width * 0.5f;

        foreach (var item in items)
        {
            x += item.size.x * 0.5f;
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            string sizeText = $"{item.size.x:0.##}x{item.size.y:0.##}x{item.size.z:0.##}m";
            go.name = $"{material}_{item.shape}_{sizeText}";
            go.transform.SetParent(row, false);
            go.transform.localPosition = new Vector3(x, item.size.y * 0.5f + 0.001f, 0f);
            go.transform.localScale = item.size;
            go.GetComponent<Renderer>().sharedMaterial = renderMat;

            var breakable = go.AddComponent<Breakable>(); // Health と ImpactDamage は RequireComponent で付く
            breakable.fragmentMaterial = profile.pattern == FractureMaterialProfile.BreakPattern.GlassPanel
                ? Breakable.FragmentMaterial.Glass : Breakable.FragmentMaterial.Wood;
            breakable.profile = profile;
            breakable.fragmentCount = item.fragments;

            // 体力(割れるのに必要なエネルギー)は実行時に Breakable が素材の靭性と大きさから決める(autoHealth)。
            // ここではノーダメージのしきい値(J)だけ決める。固定の物(壁・柱)はプレイヤーが軽くぶつかった程度では削れないようにする
            var impact = go.GetComponent<ImpactDamage>();
            impact.damageThreshold = item.dynamic ? 0.5f : 20f;
            if (profile.pattern == FractureMaterialProfile.BreakPattern.GlassPanel)
            {
                impact.damageThreshold = 2f;
                impact.instantKillEnergy = 10f;
            }
            float breakEnergy = Breakable.ComputeBreakEnergy(profile, item.size.x * item.size.y * item.size.z);

            if (item.dynamic)
            {
                var rb = go.AddComponent<Rigidbody>();
                rb.mass = Mathf.Max(0.1f, profile.density * item.size.x * item.size.y * item.size.z);
                go.AddComponent<Grabbable>();
            }

            string kind = item.dynamic ? $"rigidbody {go.GetComponent<Rigidbody>().mass:0.#}kg" : "static";
            Label(row, new Vector3(x, item.size.y + 0.45f, 0f),
                $"{material}\n{item.shape} {sizeText}\n{kind}  frag ≤{item.fragments}\nbreak {breakEnergy:0.#}J  thr {impact.damageThreshold:0.#}J");

            x += item.size.x * 0.5f + spacing;
        }
    }

    // 文字ラベル(TextMesh。どのプロジェクトにもある組み込みフォントを使う)。カメラの方を向き続ける
    static void Label(Transform parent, Vector3 localPos, string text)
    {
        var go = new GameObject("Label");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = localPos;
        var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        var tm = go.AddComponent<TextMesh>();
        tm.font = font;
        tm.text = text;
        tm.fontSize = 48;
        tm.characterSize = 0.03f;
        tm.anchor = TextAnchor.LowerCenter;
        tm.alignment = TextAlignment.Center;
        tm.color = Color.white;
        go.GetComponent<MeshRenderer>().sharedMaterial = font.material;
        go.AddComponent<LabelBillboard>();
    }

    // 素材の既定値をコピーして、断面用のマテリアルだけ設定したプロファイル(アセット)
    static FractureMaterialProfile Profile(string name, Breakable.FragmentMaterial baseType, Material interior)
    {
        string path = $"{AssetDir}/Profile_{name}.asset";
        var profile = AssetDatabase.LoadAssetAtPath<FractureMaterialProfile>(path);
        if (profile == null)
        {
            profile = ScriptableObject.CreateInstance<FractureMaterialProfile>();
            AssetDatabase.CreateAsset(profile, path);
        }
        // 既定値の数値をそのまま写す(既定値は DontSave の一時オブジェクトなので、アセットとしては保存できない)
        JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(FractureMaterialProfile.GetDefault(baseType)), profile);
        profile.interiorMaterial = interior;
        EditorUtility.SetDirty(profile);
        return profile;
    }

    static Material LitMaterial(string name, Color color, bool transparent = false)
    {
        string path = $"{AssetDir}/{name}.mat";
        var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat == null)
        {
            mat = new Material(FractureShaders.DefaultLit);
            AssetDatabase.CreateAsset(mat, path);
        }
        mat.color = color;
        if (transparent && mat.HasProperty("_Surface"))
        {
            // URP/Lit を半透明にする設定
            mat.SetFloat("_Surface", 1f);
            mat.SetFloat("_Blend", 0f);
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            mat.SetInt("_ZWrite", 0);
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
        }
        EditorUtility.SetDirty(mat);
        return mat;
    }
}
