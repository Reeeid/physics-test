using UnityEngine;
using ChaosHotel.Physics.Grab;

namespace ChaosHotel.Physics.Fracture
{
    // 計算済みの破片(メッシュ)から、見た目・当たり判定・物理を持ったGameObjectを組み立てる
    internal static class FragmentFactory
    {
        // 破片1個の生成に必要な情報
        public struct Spawn
        {
            public FractureSettings settings;
            public SharedMaterial material;    // CreateMaterialで作った、この破壊の全破片で共有するマテリアル(外側)
            public Material interiorMaterial;  // 切り口(サブメッシュ1)のマテリアル。null なら外側と同じ。アセットをそのまま使う(複製しない)
            public Mesh mesh;
            public Mesh[] colliderMeshes;      // 当たり判定用のメッシュ(凸の塊ごと)。ColliderBaker で下ごしらえ(cook)済みのもの
            public Vector3 position;
            public Quaternion rotation;        // 割れた瞬間から入れ替えまでに元の物体が回転した分
            public float volume;
            public float mass;                 // 密度 × 体積(下限あり)。弾く速さの計算にも使うので、呼び出し側で決める(→ FragmentMass)
            public Vector3 velocity;           // 元の物体の、この破片の位置での速度
            public Vector3 angularVelocity;
            public Vector3 kick;               // 割れた時のエネルギーで弾かれる速度(EnergyKick で求める)。velocity に足す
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

        // 破片の質量 = 密度 × 体積。下限を設けて物理が不安定にならないようにする(軽すぎる物は重い物に押されて暴れる)
        public static float FragmentMass(float density, float volume) => Mathf.Max(density * volume, 0.05f);

        // 割れるのに使い切れずに余ったエネルギー(excess)の一部を、破片の運動エネルギーとして配り、それぞれの弾かれる速度を返す
        //
        //   配るエネルギー  K = kineticEfficiency × excess
        //   破片 i の取り分 w_i = (1 − 距離_i / 半径)²  を合計 1 になるよう正規化
        //   速さ           v_i = √(2 w_i K / m_i)  (½ m v² = w_i K)、向きは衝突点から破片の中心へ。maxFragmentSpeed で頭打ち
        //
        // 衝突点のすぐ近くの欠片だけが弾け、離れた塊はほぼ力を受けない(距離で急に減衰させる)
        // → 大きい塊は噛み合ったまま残り、支えを失った所から重力で切り口を滑り落ちて崩れる
        // 半径(blastRadius)の中に破片の中心が1つも無いと誰も受け取れないので、半径は「一番近い破片までの距離の1.5倍」以上にする
        // 力(AddExplosionForce)ではなく速度で直接入れるので、同じエネルギーなら軽い破片ほど速く飛ぶ(エネルギーの収支が合う)
        public static void EnergyKick(FractureSettings settings, Vector3 impactPoint, float excessEnergy,
            Vector3[] centers, float[] masses, Vector3[] kicks)
        {
            int n = centers.Length;
            for (int i = 0; i < n; i++) kicks[i] = Vector3.zero;
            float energy = settings.kineticEfficiency * excessEnergy;
            if (energy <= 0f || n == 0) return;

            var weights = ImpactWeights(settings, impactPoint, centers);
            if (weights == null) return;

            for (int i = 0; i < n; i++)
            {
                if (weights[i] <= 0f) continue;
                float speed = Mathf.Sqrt(2f * energy * weights[i] / masses[i]);
                speed = Mathf.Min(speed, settings.maxFragmentSpeed);
                Vector3 dir = centers[i] - impactPoint;
                // 衝突点がちょうど中心だった時は向きが決まらないので、ランダムな向きにする
                dir = dir.sqrMagnitude > 1e-8f ? dir.normalized : Random.onUnitSphere;
                kicks[i] = dir * speed;
            }
        }

        // ぶつかってきた物の運動量(力積 J)の一部を破片に渡し、当たった向きに押し出す速度を kicks に足す
        //
        //   渡す運動量  P = momentumTransfer × J
        //   破片 i の取り分 w_i は EnergyKick と同じ(衝突点に近いほど多い)
        //   速度        Δv_i = w_i P / m_i   (運動量の収支が合う)。足した後の速さを maxFragmentSpeed で頭打ち
        //
        // 止まっていた物(壁・柱など)だけに使う。動いていた物は物理エンジンが衝突の力積をすでに本体に与えていて、
        // 破片はその速度を引き継ぐので、ここでも足すと二重になる
        // なぜ必要か: EnergyKick は衝突点から放射状に弾くだけなので、石のように弾く力が小さい素材では、
        // 穴の中で外れた欠片が周りの塊に挟まったまま止まってしまう。弾が押し込んだ向きの運動量を渡すと、欠片は向こう側へ抜ける
        // minRadius: 配る範囲の最小の半径。欠ける壊れ方では、外れた範囲(種を置いた、欠ける半径の1.5倍の球)全体に配る
        //   (石の blastRadius 0.1m のままだと、衝突点のすぐ近くの1〜2個しか押されず、他の欠片は挟まったまま残る)
        public static void MomentumKick(FractureSettings settings, Vector3 impactPoint, Vector3 impulse,
            Vector3[] centers, float[] masses, Vector3[] kicks, float minRadius = 0f)
        {
            int n = centers.Length;
            Vector3 momentum = settings.momentumTransfer * impulse;
            if (momentum.sqrMagnitude <= 1e-8f || n == 0) return;

            var weights = ImpactWeights(settings, impactPoint, centers, minRadius);
            if (weights == null) return;

            for (int i = 0; i < n; i++)
            {
                if (weights[i] <= 0f) continue;
                kicks[i] = Vector3.ClampMagnitude(kicks[i] + momentum * (weights[i] / masses[i]), settings.maxFragmentSpeed);
            }
        }

        // 衝突点に近い破片ほど大きい取り分(合計 1)。半径(blastRadius)の外の破片は 0
        //   w_i = (1 − 距離_i / 半径)² を正規化。半径の中に1つも無いと誰も受け取れないので、半径は「一番近い破片までの距離の1.5倍」以上
        // 誰も受け取れない時は null
        static float[] ImpactWeights(FractureSettings settings, Vector3 impactPoint, Vector3[] centers, float minRadius = 0f)
        {
            int n = centers.Length;
            float nearest = float.MaxValue;
            for (int i = 0; i < n; i++) nearest = Mathf.Min(nearest, Vector3.Distance(centers[i], impactPoint));
            float radius = Mathf.Max(Mathf.Max(settings.blastRadius, minRadius), nearest * 1.5f);

            float totalWeight = 0f;
            var weights = new float[n];
            for (int i = 0; i < n; i++)
            {
                float f = Mathf.Clamp01(1f - Vector3.Distance(centers[i], impactPoint) / radius);
                weights[i] = f * f;
                totalWeight += weights[i];
            }
            if (totalWeight <= 0f) return null;
            for (int i = 0; i < n; i++) weights[i] /= totalWeight;
            return weights;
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
            // 破片がへこんだ形(穴の開いた塊を割った時など)なら、凸の塊ごとの当たり判定を複数持たせる(複合コライダー)
            foreach (var colliderMesh in spawn.colliderMeshes)
            {
                var meshCollider = fragment.AddComponent<MeshCollider>();
                meshCollider.convex = true; // 動くRigidbodyで使うには凸形状が必須
                meshCollider.cookingOptions = ColliderBaker.Options;
                meshCollider.sharedMesh = colliderMesh;
            }

            // 破片が消える時に、このメッシュとマテリアル(共有分の参照)も破棄する
            fragment.AddComponent<FragmentResources>().Init(spawn.mesh, spawn.colliderMeshes, spawn.material);

            var settings = spawn.settings;
            var rb = fragment.AddComponent<Rigidbody>();
            rb.mass = spawn.mass;
            rb.linearDamping = settings.drag;
            // 元の物体が動いてたなら、その勢いのまま破片になる。そこに割れた時のエネルギーで弾かれた分を足す
            rb.linearVelocity = spawn.velocity + spawn.kick;
            // 弾かれた破片は少し回転させる(速さ 1m/s あたり最大 2rad/s。まっすぐ飛ぶだけだと作り物っぽい)
            rb.angularVelocity = spawn.angularVelocity + Random.insideUnitSphere * (spawn.kick.magnitude * 2f);

            fragment.AddComponent<Grabbable>(); // 残骸は拾える
            return fragment;
        }
    }
}
