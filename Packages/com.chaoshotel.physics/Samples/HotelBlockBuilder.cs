using UnityEngine;
using ChaosHotel.Physics.Fracture;
using ChaosHotel.Physics.Damage;
using ChaosHotel.Physics.Structure;

namespace ChaosHotel.Physics.Samples
{
    // 柱と梁の骨組みで、数階建てのホテルの一角を生成する(支えのグラフの動作確認用のサンプル)
    // 空のGameObjectを地面の上に置いて付け、コンポーネント名を右クリック >「ホテル棟を生成」
    //
    // 支えのつながり(上から):
    //   壁・窓 → 床板 → 梁(区画ごと。両端が柱に載る) → 柱 → 下の階の床板 → ... → 1階の柱 → 地面
    //
    //   ・梁・床板・壁は「大きく壊れる」(支えが1つでも消えたら落ちる)、柱は「小さく壊れる」(支えが残っていれば立つ)
    //   ・床板は梁の上に、両端を半分ずつ載せている
    //   ・上の階の柱は床板の上に立つ(複数の床板にまたがるので、1枚落ちても残る)
    //   ・梁は区画ごとに分け、隣の梁とは4cm離している(つながっていると、片側の柱を抜いても隣の梁にぶら下がって残る)
    //   ・正面は腰壁 + ガラス + 垂れ壁の窓。右側は入口として開けてある
    //
    // 試すこと: 角の柱を抜く → その柱に載っていた梁 → その区画の床板 → 上の階の角の柱 → … と、その一角だけが崩れる
    public class HotelBlockBuilder : MonoBehaviour
    {
        [Header("規模")]
        public int baysX = 2;          // 横方向の柱の間の数
        public int baysZ = 2;          // 奥行方向の柱の間の数
        public int stories = 3;
        public float bay = 3f;         // 柱の間隔

        [Header("部材の寸法")]
        public float columnSize = 0.6f;
        public float storyClear = 2.6f; // 床から梁の下までの高さ
        public float beamHeight = 0.4f;
        public float beamWidth = 0.3f;
        public float slabThickness = 0.18f;
        public float wallThickness = 0.15f;

        // 体力(割れるのに必要なエネルギー)は Breakable が素材の靭性と部材の大きさから決める(autoHealth)。
        // ここで決めるのは「1回の衝突でこれ以下はノーダメージ」のしきい値(J)と、自然回復の速さだけ
        [Header("体力(単位は J)")]
        [Tooltip("柱・梁・床: 小さな衝撃ではダメージが入らないが、入ったら蓄積する")]
        public float frameDamageThreshold = 50f;
        public float wallDamageThreshold = 20f;
        public float glassDamageThreshold = 2f;
        [Tooltip("ガラスはこのエネルギー以上の衝突で一撃で割れる")]
        public float glassInstantKillEnergy = 10f;
        [Tooltip("体力が0から満タンに戻るまでの秒数")]
        public float regenFullSeconds = 200f;

        const float WallTopGap = 0.05f; // 壁と上の梁の隙間(梁を支えない間仕切りにする。構造の接触判定3cmより大きく)
        const float BeamGap = 0.04f;    // 隣り合う梁の隙間(つながらないように。構造の接触判定3cmより大きく)

        Material concreteMat, woodMat, glassMat;

        [ContextMenu("ホテル棟を生成")]
        void Build()
        {
            var root = new GameObject("HotelBlock").transform;
            root.SetParent(transform, false);

            concreteMat = CreateMaterial(new Color(0.72f, 0.7f, 0.66f), false);
            woodMat = CreateMaterial(new Color(0.62f, 0.47f, 0.32f), false);
            glassMat = CreateMaterial(new Color(0.7f, 0.85f, 1f, 0.35f), true);

            float width = baysX * bay, depth = baysZ * bay;
            float x0 = -width * 0.5f, z0 = -depth * 0.5f;
            float floorY = 0f;

            for (int s = 0; s < stories; s++)
            {
                var story = new GameObject($"{s + 1}F").transform;
                story.SetParent(root, false);
                float beamY = floorY + storyClear;

                // 柱(格子の交点)
                for (int i = 0; i <= baysX; i++)
                for (int j = 0; j <= baysZ; j++)
                    Frame(story, $"Column_{i}_{j}", new Vector3(x0 + i * bay, floorY + storyClear * 0.5f, z0 + j * bay),
                        new Vector3(columnSize, storyClear, columnSize))
                        .GetComponent<StructuralMember>().collapse = StructuralMember.CollapseScale.Small;

                // 梁(区画ごと。両端が柱の上に半分ずつ載る)
                for (int i = 0; i < baysX; i++)
                for (int j = 0; j <= baysZ; j++)
                    Frame(story, $"Beam_{i}_{j}", new Vector3(x0 + (i + 0.5f) * bay, beamY + beamHeight * 0.5f, z0 + j * bay),
                        new Vector3(bay - BeamGap, beamHeight, beamWidth));

                // 床板(区画ごと。奥行方向の両端が、梁の上に半分ずつ載る)
                float slabY = beamY + beamHeight + slabThickness * 0.5f;
                for (int i = 0; i < baysX; i++)
                for (int j = 0; j < baysZ; j++)
                    Frame(story, $"Slab_{i}_{j}", new Vector3(x0 + (i + 0.5f) * bay, slabY, z0 + (j + 0.5f) * bay),
                        new Vector3(bay, slabThickness, bay));

                // 壁(柱と柱の間)
                float wallH = storyClear - WallTopGap;
                float span = bay - columnSize;
                for (int i = 0; i < baysX; i++)
                {
                    float cx = x0 + (i + 0.5f) * bay;
                    Window(story, $"FrontWindow_{i}", new Vector3(cx, floorY, z0), span, wallH, alongX: true); // 正面: 窓
                    Wall(story, $"BackWall_{i}", new Vector3(cx, floorY + wallH * 0.5f, z0 + depth),            // 背面: 壁
                        new Vector3(span, wallH, wallThickness));
                }
                for (int j = 0; j < baysZ; j++)
                {
                    float cz = z0 + (j + 0.5f) * bay;
                    Wall(story, $"SideWall_{j}", new Vector3(x0, floorY + wallH * 0.5f, cz),                    // 左側面: 壁
                        new Vector3(wallThickness, wallH, span));
                    // 右側面は入口として開けておく
                }

                floorY = slabY + slabThickness * 0.5f;
            }

#if UNITY_EDITOR
            UnityEditor.Undo.RegisterCreatedObjectUndo(root.gameObject, "Build Hotel Block");
#endif
        }

        // 腰壁(0.9m) + ガラス(1.2m) + 垂れ壁(残り)。ガラスは腰壁に、垂れ壁はガラスに載り、垂れ壁は横の柱にも留まっている
        void Window(Transform parent, string name, Vector3 basePos, float span, float wallH, bool alongX)
        {
            float sill = 0.9f, glassH = 1.2f, header = wallH - sill - glassH;
            Vector3 Size(float h, float t) => alongX ? new Vector3(span, h, t) : new Vector3(t, h, span);

            Wall(parent, name + "_Sill", basePos + Vector3.up * (sill * 0.5f), Size(sill, wallThickness));
            var glass = Create(parent, name + "_Glass", basePos + Vector3.up * (sill + glassH * 0.5f), Size(glassH, 0.04f),
                Breakable.FragmentMaterial.Glass, glassMat, 8, glassDamageThreshold);
            glass.GetComponent<ImpactDamage>().instantKillEnergy = glassInstantKillEnergy; // 強く当たれば一撃で割れる
            if (header > 0.05f)
                Wall(parent, name + "_Header", basePos + Vector3.up * (sill + glassH + header * 0.5f), Size(header, wallThickness));
        }

        GameObject Frame(Transform parent, string name, Vector3 pos, Vector3 size) =>
            Create(parent, name, pos, size, Breakable.FragmentMaterial.Stone, concreteMat, 10, frameDamageThreshold);

        void Wall(Transform parent, string name, Vector3 pos, Vector3 size) =>
            Create(parent, name, pos, size, Breakable.FragmentMaterial.Wood, woodMat, 6, wallDamageThreshold);

        GameObject Create(Transform parent, string name, Vector3 localPos, Vector3 size, Breakable.FragmentMaterial material,
            Material renderMat, int fragments, float threshold)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = size;
            go.GetComponent<Renderer>().sharedMaterial = renderMat;

            var breakable = go.AddComponent<Breakable>(); // HealthとImpactDamageもRequireComponentで付く
            breakable.fragmentMaterial = material;
            breakable.fragmentCount = fragments;

            // 最大体力は実行時に Breakable が決めるので、回復の速さだけ同じ式で先に求めておく(regenFullSeconds で全快)
            var health = go.GetComponent<Health>();
            float breakEnergy = Breakable.ComputeBreakEnergy(breakable.Profile, size.x * size.y * size.z, breakable.strengthMultiplier);
            health.regenPerSecond = breakEnergy / Mathf.Max(1f, regenFullSeconds);
            health.regenDelay = 30f;
            go.GetComponent<ImpactDamage>().damageThreshold = threshold;

            go.AddComponent<StructuralMember>().collapse = StructuralMember.CollapseScale.Large; // 柱だけ呼び出し側でSmallにする
            return go;
        }

        static Material CreateMaterial(Color color, bool transparent)
        {
            var mat = new Material(FractureShaders.DefaultLit) { color = color }; // URP が無いプロジェクトでも null にならないシェーダー
            // _Surface は URP/Lit の設定。他のシェーダーになった時は触らない(不透明のまま)
            if (transparent && mat.HasProperty("_Surface"))
            {
                // URP/Litを半透明にする設定
                mat.SetFloat("_Surface", 1f);
                mat.SetFloat("_Blend", 0f);
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                mat.SetInt("_ZWrite", 0);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            }
            return mat;
        }
    }
}
