using UnityEngine;
using ChaosHotel.Physics.Fracture;
using ChaosHotel.Physics.Damage;
using ChaosHotel.Physics.Structure;

namespace ChaosHotel.Physics.Samples
{
    // 構造グラフを試すための、2階建ての小さな建物を生成する
    // 空のGameObjectに付けて、Inspectorのコンポーネント名を右クリック >「テスト用の建物を生成」
    //
    // 想定している遊び方:
    //   ・1階の柱を1本抜く → 床板(大きく壊れる)が落ち、2階ごと崩れる
    //   ・2階の柱を1本抜く → 2階の床板だけが落ちる
    //   ・床板が落ちると、横に付いたバルコニーの梁も支えを失って落ちる
    public class StructureTestBuilder : MonoBehaviour
    {
        public Vector2 footprint = new Vector2(3.4f, 3.4f); // 床板の大きさ
        public float storyHeight = 2.5f;     // 柱の高さ
        public float pillarSize = 0.3f;
        public float slabThickness = 0.25f;
        public int stories = 2;
        public bool addBalcony = true;
        // 最大体力(割れるのに必要なエネルギー)は Breakable が素材の靭性と大きさから決める(autoHealth)
        [Header("部材の体力(単位は J。小さな衝撃ではダメージが入らないが、入ったら蓄積する)")]
        public float memberDamageThreshold = 50f;
        [Tooltip("体力が0から満タンに戻るまでの秒数")]
        public float memberRegenFullSeconds = 200f;
        public float memberRegenDelay = 30f;

        [ContextMenu("テスト用の建物を生成")]
        void Build()
        {
            var root = new GameObject("TestStructure").transform;
            root.SetParent(transform, false);

            var woodMat = CreateMaterial(new Color(0.6f, 0.45f, 0.3f));
            var stoneMat = CreateMaterial(new Color(0.6f, 0.6f, 0.62f));

            float inset = 0.2f; // 柱を床板の端から少し内側に立てる
            float hx = footprint.x * 0.5f - inset - pillarSize * 0.5f;
            float hz = footprint.y * 0.5f - inset - pillarSize * 0.5f;
            float y = 0f;

            for (int s = 0; s < stories; s++)
            {
                for (int i = 0; i < 4; i++)
                {
                    float px = (i & 1) == 0 ? -hx : hx;
                    float pz = (i & 2) == 0 ? -hz : hz;
                    CreateMember(root, $"Pillar_{s + 1}F_{i}", new Vector3(px, y + storyHeight * 0.5f, pz),
                        new Vector3(pillarSize, storyHeight, pillarSize), Breakable.FragmentMaterial.Wood, woodMat);
                }
                y += storyHeight;

                // 床板は大きく壊れる(4本の柱のどれか1本でも消えたら落ちる)
                CreateMember(root, $"Slab_{s + 1}F", new Vector3(0f, y + slabThickness * 0.5f, 0f),
                    new Vector3(footprint.x, slabThickness, footprint.y), Breakable.FragmentMaterial.Stone, stoneMat)
                    .collapse = StructuralMember.CollapseScale.Large;

                if (addBalcony && s == 0)
                {
                    // 床板の側面に横から取り付けた片持ちの梁(下に支えが無いので、横の接合部だけで持っている)
                    float length = 1.5f;
                    CreateMember(root, "BalconyBeam", new Vector3(footprint.x * 0.5f + length * 0.5f, y + slabThickness * 0.5f, 0f),
                        new Vector3(length, 0.2f, 0.4f), Breakable.FragmentMaterial.Wood, woodMat);
                }
                y += slabThickness;
            }

#if UNITY_EDITOR
            UnityEditor.Undo.RegisterCreatedObjectUndo(root.gameObject, "Build Test Structure");
#endif
        }

        StructuralMember CreateMember(Transform parent, string name, Vector3 localPos, Vector3 size, Breakable.FragmentMaterial material, Material renderMat)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = size;
            go.GetComponent<Renderer>().sharedMaterial = renderMat;

            var breakable = go.AddComponent<Breakable>();
            breakable.fragmentMaterial = material;
            breakable.fragmentCount = material == Breakable.FragmentMaterial.Stone ? 10 : 6;

            // HealthとImpactDamageはBreakableのRequireComponentで自動的に付いている
            var health = go.GetComponent<Health>();
            float breakEnergy = Breakable.ComputeBreakEnergy(breakable.Profile, size.x * size.y * size.z, breakable.strengthMultiplier);
            health.regenPerSecond = breakEnergy / Mathf.Max(1f, memberRegenFullSeconds);
            health.regenDelay = memberRegenDelay;
            go.GetComponent<ImpactDamage>().damageThreshold = memberDamageThreshold;

            return go.AddComponent<StructuralMember>();
        }

        static Material CreateMaterial(Color color)
        {
            var shader = FractureShaders.DefaultLit; // URP が無いプロジェクトでも null にならないシェーダー
            var mat = new Material(shader) { color = color };
            return mat;
        }
    }
}
