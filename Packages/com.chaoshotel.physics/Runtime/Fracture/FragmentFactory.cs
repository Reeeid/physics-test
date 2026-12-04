using UnityEngine;
using ChaosHotel.Physics.Grab;

namespace ChaosHotel.Physics.Fracture
{
    // 計算済みの破片(メッシュ)から、見た目・当たり判定・物理を持ったGameObjectを組み立てる
    public static class FragmentFactory
    {
        // 破片1個の生成に必要な情報
        public struct Spawn
        {
            public FractureSettings settings;
            public SharedMaterial material;    // CreateMaterialで作った、この破壊の全破片で共有するマテリアル(外側)
            public Material interiorMaterial;  // 切り口(サブメッシュ1)のマテリアル。null なら外側と同じ。アセットをそのまま使う(複製しない)
            public Mesh mesh;
            public Mesh colliderMesh;          // 当たり判定用のメッシュ。ColliderBaker で下ごしらえ(cook)済みのもの
            public Vector3 position;
            public Quaternion rotation;        // 割れた瞬間から入れ替えまでに元の物体が回転した分
            public Vector3 impactPoint;
            public float volume;
            public Vector3 velocity;           // 元の物体の、この破片の位置での速度
            public Vector3 angularVelocity;
        }

        // 破片用のマテリアルを作る。1回の破壊につき1つだけ作り、全破片で共有する(複製の数を減らし、まとめて描画しやすくする)
        public static SharedMaterial CreateMaterial(FractureSettings settings, Material baseMaterial)
        {
            // TextMeshProのシェーダーはフォントアトラス(ほぼ透明な画像)から文字をくり抜いて描く特殊なものなので、
            // 破片に流用すると全部透明になる。文字の色だけ引き継いだ普通のマテリアルに差し替える
            bool isTextMaterial = baseMaterial != null && baseMaterial.shader.name.Contains("TextMeshPro");
            Material material;
            if (baseMaterial == null || isTextMaterial)
            {
                Color c = settings.fallbackColor;
                if (isTextMaterial && baseMaterial.HasProperty("_FaceColor"))
                    c = baseMaterial.GetColor("_FaceColor");
                material = new Material(FractureShaders.DefaultLit) { color = c }; // URP が無いプロジェクトでも null にならないシェーダー
            }
            else
            {
                material = new Material(baseMaterial);
            }

            // _Color/_BaseColorを持たないシェーダーは.colorに触ると警告が出るのでガードする
            if (material.HasProperty("_Color") || material.HasProperty("_BaseColor"))
            {
                var c = material.color;
                if (settings.transparent)
                {
                    c.a = settings.fallbackColor.a; // 元のアルファ値がどうであれ、狙った透明度にする
                }
                else
                {
                    c.a = 1f; // 元のマテリアルが半透明設定だった場合に備えて不透明に戻す
                    if (material.HasProperty("_Surface")) material.SetFloat("_Surface", 0f);
                }
                material.color = c;
            }

            // 切り口(元メッシュに無い面)のUVは平面投影なので、元のマテリアルのAlpha Clipping(テクスチャのアルファで
            // 切り抜く機能)が切り口を透明に抜いてしまうことがある。破片では無効化する
            if (material.HasProperty("_AlphaClip")) material.SetFloat("_AlphaClip", 0f);
            material.DisableKeyword("_ALPHATEST_ON");

            // 両面とも描画する(万一どこかの面の裏表が逆でも、中が透けて見えないように)
            if (material.HasProperty("_Cull")) material.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);

            return new SharedMaterial(material);
        }

        public static GameObject Create(Spawn spawn)
        {
            var fragment = new GameObject("Fragment");
            // 破片の頂点は割れた瞬間のワールド軸基準で作ってあるので、元の物体の回転そのものは掛けない(二重に回転する)
            fragment.transform.SetPositionAndRotation(spawn.position, spawn.rotation);

            fragment.AddComponent<MeshFilter>().sharedMesh = spawn.mesh;
            // マテリアルはサブメッシュの数だけ割り当てる(多く渡すと、余った分で最後のサブメッシュがもう一度描かれてしまう)
            // ボロノイの破片はサブメッシュ1が切り口なので、断面用のマテリアルを割り当てる
            var outer = spawn.material.Material;
            fragment.AddComponent<MeshRenderer>().sharedMaterials = spawn.mesh.subMeshCount >= 2
                ? new[] { outer, spawn.interiorMaterial != null ? spawn.interiorMaterial : outer }
                : new[] { outer };

            // 当たり判定は最初から正確な形(凸MeshCollider)にする。箱で代用すると、斜めに切れた破片の外枠の箱が
            // 隣の破片の箱と大きく重なり、生成した瞬間に押し離し合って爆発したように崩れてしまう
            // 当たり判定用のメッシュはわずかに内側に縮めてあり(ぴったり噛み合った破片同士が生成時に押し合わないように)、
            // 下ごしらえ(cook)も ColliderBaker で済んでいる。convex と cookingOptions を下ごしらえと同じにしてから
            // sharedMesh を入れること(順番が逆だと、凸でない形で一度計算してから凸で計算し直す無駄が出る)
            var meshCollider = fragment.AddComponent<MeshCollider>();
            meshCollider.convex = true; // 動くRigidbodyで使うには凸形状が必須
            meshCollider.cookingOptions = ColliderBaker.Options;
            meshCollider.sharedMesh = spawn.colliderMesh;

            // 破片が消える時に、このメッシュ2つとマテリアル(共有分の参照)も破棄する
            fragment.AddComponent<FragmentResources>().Init(spawn.mesh, spawn.colliderMesh, spawn.material);

            var settings = spawn.settings;
            var rb = fragment.AddComponent<Rigidbody>();
            rb.mass = Mathf.Max(settings.density * spawn.volume, 0.05f); // 質量=密度×体積。下限を設けて物理が不安定にならないようにする
            rb.linearDamping = settings.drag;
            rb.linearVelocity = spawn.velocity; // 元の物体が動いてたなら、その勢いのまま破片になる

            // 衝突点のすぐ近くの欠片だけ弾け飛ばし、離れた塊はほぼ力を受けない(距離で急に減衰させる)
            // → 大きい塊は噛み合ったまま残り、支えを失った所から重力で切り口を滑り落ちて崩れる
            float falloff = Mathf.Clamp01(1f - Vector3.Distance(spawn.position, spawn.impactPoint) / settings.blastRadius);
            falloff *= falloff;
            rb.AddExplosionForce(settings.explosionForce * falloff, spawn.impactPoint, settings.blastRadius, 0.2f, ForceMode.Impulse);
            rb.angularVelocity = spawn.angularVelocity + Random.insideUnitSphere * settings.explosionForce * falloff;

            fragment.AddComponent<Grabbable>(); // 残骸は拾える
            return fragment;
        }
    }
}
