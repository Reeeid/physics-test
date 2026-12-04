using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 素材ごとの壊れ方の設定。アセットとして作るとInspectorで調整でき、同じ素材の物体同士で共有できる
    // (Project右クリック > Create > Chaos Hotel > Fracture Material Profile)
    // Breakableにプロファイルを設定しなかった場合は、fragmentMaterial(Wood/Glass/Stone)に応じた既定値を使う
    [CreateAssetMenu(menuName = "Chaos Hotel/Fracture Material Profile", fileName = "FractureMaterialProfile")]
    public class FractureMaterialProfile : ScriptableObject
    {
        public enum BreakPattern
        {
            Voronoi,    // 3Dボロノイで元メッシュを切り出す(木・石など)
            GlassPanel, // 板を衝突点中心の2Dボロノイで割り、薄い破片にする(ガラス)
        }

        public BreakPattern pattern = BreakPattern.Voronoi;

        [Header("飛び散り方")]
        [Tooltip("衝突点のすぐ近くの破片を弾き飛ばす強さ")]
        public float explosionForce = 3f;
        [Tooltip("衝突点からこの距離より遠い破片には力をかけない(重力で自然に崩れる)")]
        public float blastRadius = 0.5f;
        [Tooltip("破片の空気抵抗")]
        public float drag = 0.3f;

        [Header("割れた形")]
        [Tooltip("破片を木目(物体の一番長い辺)の方向に何倍細長くするか。1なら普通のボロノイ")]
        public float grainStretch = 1f;
        [Tooltip("元メッシュが無い物体用の予備の塊生成で使う凹凸の強さ")]
        public float jitter = 0.2f;

        [Header("重さ・見た目")]
        [Tooltip("密度。元の物体にRigidbodyがあれば、そのmassから計算した値が優先される")]
        public float density = 15f;
        [Tooltip("元の物体にマテリアルが無い時の色。半透明の時はアルファ値が透明度になる")]
        public Color fallbackColor = new Color(0.55f, 0.4f, 0.25f);
        [Tooltip("破片を半透明にする(ガラス用)")]
        public bool transparent;
        [Tooltip("切り口(断面)に使うマテリアル。壁紙の下のコンクリート、木の生地など。空なら外側と同じマテリアル\n" +
                 "メッシュの UV チャンネル3 に、元の物体の座標(xyz, m)と縁からの近さ(w)が入っている(立体テクスチャ用)")]
        public Material interiorMaterial;

        static FractureMaterialProfile defaultWood, defaultGlass, defaultStone;

        // ドメインをリロードしない設定(Enter Play Mode Options)では、前回の Play で作った既定値が static に残る。
        // 実行中に既定値を書き換えていた場合にその値を持ち越さないよう、Play の開始時に破棄して作り直させる
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            DestroyDefault(ref defaultWood);
            DestroyDefault(ref defaultGlass);
            DestroyDefault(ref defaultStone);
        }

        static void DestroyDefault(ref FractureMaterialProfile profile)
        {
            if (profile != null) DestroyImmediate(profile); // DontSave なので、捨てるだけだとエディタに残り続ける
            profile = null;
        }

        // プロファイルを設定していない物体用の既定値(コードの中で一度だけ作って使い回す)
        public static FractureMaterialProfile GetDefault(Breakable.FragmentMaterial type)
        {
            switch (type)
            {
                case Breakable.FragmentMaterial.Glass:
                    if (defaultGlass == null)
                        defaultGlass = CreateDefault("Glass", BreakPattern.GlassPanel, explosion: 6f, blast: 0.8f, drag: 0.2f,
                            grain: 1f, jitter: 0.15f, density: 8f, color: new Color(0.75f, 0.9f, 1f, 0.5f), transparent: true);
                    return defaultGlass;

                case Breakable.FragmentMaterial.Stone:
                    // 石は当たった所だけ欠けて、残りは自重で崩れる(飛び散らない)
                    if (defaultStone == null)
                        defaultStone = CreateDefault("Stone", BreakPattern.Voronoi, explosion: 0.1f, blast: 0.1f, drag: 1f,
                            grain: 1f, jitter: 0.3f, density: 40f, color: new Color(0.5f, 0.5f, 0.5f), transparent: false);
                    return defaultStone;

                default:
                    // 木は木目に沿って4倍細長い、ささくれ・割り箸状の破片になる
                    if (defaultWood == null)
                        defaultWood = CreateDefault("Wood", BreakPattern.Voronoi, explosion: 3f, blast: 0.5f, drag: 0.3f,
                            grain: 4f, jitter: 0.2f, density: 15f, color: new Color(0.55f, 0.4f, 0.25f), transparent: false);
                    return defaultWood;
            }
        }

        static FractureMaterialProfile CreateDefault(string name, BreakPattern pattern, float explosion, float blast, float drag,
            float grain, float jitter, float density, Color color, bool transparent)
        {
            var profile = CreateInstance<FractureMaterialProfile>();
            profile.name = "Default " + name;
            profile.hideFlags = HideFlags.DontSave; // シーンやアセットに保存されないようにする
            profile.pattern = pattern;
            profile.explosionForce = explosion;
            profile.blastRadius = blast;
            profile.drag = drag;
            profile.grainStretch = grain;
            profile.jitter = jitter;
            profile.density = density;
            profile.fallbackColor = color;
            profile.transparent = transparent;
            return profile;
        }

        // 1回の破壊で使う設定の値をまとめて取り出す(密度だけは物体ごとに上書きされることがある)
        public FractureSettings ToSettings()
        {
            return new FractureSettings
            {
                pattern = pattern,
                explosionForce = explosionForce,
                blastRadius = Mathf.Max(0.001f, blastRadius),
                drag = drag,
                grainStretch = Mathf.Max(1f, grainStretch),
                jitter = jitter,
                density = density,
                fallbackColor = fallbackColor,
                transparent = transparent,
                interiorMaterial = interiorMaterial,
            };
        }
    }

    // 1回の破壊で使う設定値のコピー(ScriptableObjectを直接書き換えないように値で持ち回る)
    public struct FractureSettings
    {
        public FractureMaterialProfile.BreakPattern pattern;
        public float explosionForce;
        public float blastRadius;
        public float drag;
        public float grainStretch;
        public float jitter;
        public float density;
        public Color fallbackColor;
        public bool transparent;
        public Material interiorMaterial; // null なら外側と同じ
    }

    // 計算済みの破片1個分(メッシュはこの中心を原点にしたローカル座標。軸は割れた瞬間のワールド軸)
    // ボロノイの破片は、メッシュがサブメッシュ0 = 元の表面、サブメッシュ1 = 切り口 の2つを持つ(ガラス・予備の塊は1つ)
    public struct FracturePiece
    {
        public Mesh mesh;
        public Vector3 center;
        public float volume;
        public int cell;          // ボロノイのセル番号(種の番号)。ボロノイ以外は -1
        public int[] neighbors;   // 切り口を共有している(材料がつながっている)隣のセルの番号。ボロノイ以外は null
                                  // 今は使っていない。穴が開く・欠ける壊れ方で「残る塊」をまとめるのに使う予定

        public FracturePiece(Mesh mesh, Vector3 center, float volume)
        {
            this.mesh = mesh;
            this.center = center;
            this.volume = volume;
            cell = -1;
            neighbors = null;
        }
    }
}
