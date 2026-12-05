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

        // 割れるのに必要なエネルギー E_c = toughness × V^(2/3) × (Breakable の strengthMultiplier)
        //   V^(2/3) は「大きさ L の物の断面積 L²」の目安。割るには断面を作るだけのエネルギーが要る、という破壊力学の考え方
        //   (グリフィスの破壊エネルギー G [J/m²] × 新しくできる面積)を、形を問わず使える簡略式にしたもの
        //   質量は L³、割れるエネルギーは L² で増えるので、大きい物ほど自分の重さで落ちた時に割れやすい(現実と同じ傾向)
        // 値は実物の数値ではなく、このゲームの密度(実物の数十分の一)に合わせて調整したもの
        [Header("丈夫さ")]
        [Tooltip("靭性(J/m²)。割れるのに必要なエネルギー = 靭性 × 体積^(2/3)。大きいほど割れにくい")]
        public float toughness = 300f;

        [Header("飛び散り方")]
        [Tooltip("割れるのに使い切れずに余ったエネルギーのうち、破片の運動エネルギーになる割合(0〜1)。残りは音・熱・細かい粉になったとみなす\n" +
                 "余りが大きいほど破片の数も増える(強く当たるほど細かく割れる)")]
        [Range(0f, 1f)] public float kineticEfficiency = 0.15f;
        [Tooltip("余ったエネルギーを配る範囲。衝突点からこの距離より遠い破片は力を受けない(重力で自然に崩れる)")]
        public float blastRadius = 0.5f;
        [Tooltip("止まっていた物(壁・柱など)が割れた時、ぶつかってきた物の運動量(力積)のうち破片に渡す割合(0〜1)\n" +
                 "衝突点に近い破片ほど多く受け取り、当たった向きに押し出される(弾が当たった所の欠片が向こう側へ抜ける)。動いていた物は物理エンジンが力積を与え済みなので使わない")]
        [Range(0f, 1f)] public float momentumTransfer = 0.5f;
        [Tooltip("破片を弾く速さの上限(m/s)。速すぎる破片が薄い物をすり抜けないように")]
        public float maxFragmentSpeed = 20f;

        // 欠ける壊れ方: 体力が0になっても全体は砕けず、衝突点の周りだけが外れる。残りは1つ(または折れて複数)の塊として残り、また欠けられる
        //   外れる範囲の半径 r = chipRadiusScale × V^(1/3) × √(1 + 余り ÷ 割れるエネルギー)
        //   (新しくできる面の面積 πr² × 靭性 が受けたエネルギーに比例する、という見積もりから。弱い一撃は表面が欠け、強い一撃は穴が開く)
        //   r が物体全体を覆うほど大きければ、今まで通り全体が砕ける。柱・梁は断面全体が外れると2つに折れる
        [Header("欠け方")]
        [Tooltip("体力が0になった時、衝突点の周りだけを欠けさせる(残りは塊として残る)。オフなら全体が砕ける")]
        public bool chipping = true;
        [Tooltip("欠ける範囲の大きさ。半径 = この値 × 体積^(1/3) × √(1 + 余り ÷ 割れるエネルギー)")]
        public float chipRadiusScale = 0.5f;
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
                        defaultGlass = CreateDefault("Glass", BreakPattern.GlassPanel, toughness: 15f, efficiency: 0.3f, blast: 0.8f, drag: 0.2f,
                            grain: 1f, jitter: 0.15f, density: 8f, color: new Color(0.75f, 0.9f, 1f, 0.5f), transparent: true);
                    return defaultGlass;

                case Breakable.FragmentMaterial.Stone:
                    // 石は当たった所だけ欠けて、残りは自重で崩れる(飛び散らない)
                    if (defaultStone == null)
                        defaultStone = CreateDefault("Stone", BreakPattern.Voronoi, toughness: 800f, efficiency: 0.05f, blast: 0.1f, drag: 1f,
                            grain: 1f, jitter: 0.3f, density: 40f, color: new Color(0.5f, 0.5f, 0.5f), transparent: false);
                    return defaultStone;

                default:
                    // 木は木目に沿って4倍細長い、ささくれ・割り箸状の破片になる
                    if (defaultWood == null)
                        defaultWood = CreateDefault("Wood", BreakPattern.Voronoi, toughness: 300f, efficiency: 0.15f, blast: 0.5f, drag: 0.3f,
                            grain: 4f, jitter: 0.2f, density: 15f, color: new Color(0.55f, 0.4f, 0.25f), transparent: false);
                    return defaultWood;
            }
        }

        // 靭性の既定値の目安(ホテルのサンプルの部材で、3m 落ちると割れ、弾(2kg・25m/s = 625J)なら柱は2発):
        //   ガラス 15  … 窓 1枚(2.4×1.2×0.04m)で 3.5J。軽く当たっても割れる
        //   木     300 … 30cm の箱で 27J、壁 1枚で 280J
        //   石     800 … 30cm の箱で 72J、梁 400J、柱 765J、床板 1100J
        static FractureMaterialProfile CreateDefault(string name, BreakPattern pattern, float toughness, float efficiency, float blast, float drag,
            float grain, float jitter, float density, Color color, bool transparent)
        {
            var profile = CreateInstance<FractureMaterialProfile>();
            profile.name = "Default " + name;
            profile.hideFlags = HideFlags.DontSave; // シーンやアセットに保存されないようにする
            profile.pattern = pattern;
            profile.toughness = toughness;
            profile.kineticEfficiency = efficiency;
            profile.blastRadius = blast;
            profile.drag = drag;
            profile.grainStretch = grain;
            profile.jitter = jitter;
            profile.density = density;
            profile.fallbackColor = color;
            profile.transparent = transparent;
            profile.chipping = pattern == BreakPattern.Voronoi; // ガラスは欠けない(板全体が割れる)
            return profile;
        }

        // 1回の破壊で使う設定の値をまとめて取り出す(密度だけは物体ごとに上書きされることがある)
        internal FractureSettings ToSettings()
        {
            return new FractureSettings
            {
                pattern = pattern,
                toughness = Mathf.Max(0f, toughness),
                kineticEfficiency = Mathf.Clamp01(kineticEfficiency),
                momentumTransfer = Mathf.Clamp01(momentumTransfer),
                blastRadius = Mathf.Max(0.001f, blastRadius),
                maxFragmentSpeed = Mathf.Max(0f, maxFragmentSpeed),
                chipping = chipping && pattern == BreakPattern.Voronoi,
                chipRadiusScale = Mathf.Max(0f, chipRadiusScale),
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
    internal struct FractureSettings
    {
        public FractureMaterialProfile.BreakPattern pattern;
        public float toughness;
        public float kineticEfficiency;
        public float momentumTransfer;
        public float blastRadius;
        public float maxFragmentSpeed;
        public bool chipping;
        public float chipRadiusScale;
        public float drag;
        public float grainStretch;
        public float jitter;
        public float density;
        public Color fallbackColor;
        public bool transparent;
        public Material interiorMaterial; // null なら外側と同じ
    }

    // 欠ける壊れ方で残った塊1個分(切り口でつながったセルをまとめたもの)。メッシュは中心を原点、軸は割れた瞬間のワールド軸
    internal struct FracturePart
    {
        public Mesh mesh;        // 全セルの表面 + 外から見える切り口(サブメッシュ0 = 表面、1 = 切り口)
        public Vector3 center;
        public float volume;
        public Mesh[] colliders; // 凸の塊ごとの当たり判定(中心基準、内側に縮めてある)。複合コライダーにする
        public ConvexCell[] convexCells; // 次に割る時のための凸の塊(→ ConvexCell)
    }

    // 計算済みの破片1個分(メッシュはこの中心を原点にしたローカル座標。軸は割れた瞬間のワールド軸)
    // ボロノイの破片は、メッシュがサブメッシュ0 = 元の表面、サブメッシュ1 = 切り口 の2つを持つ(ガラス・予備の塊は1つ)
    internal struct FracturePiece
    {
        public Mesh mesh;
        public Vector3 center;
        public float volume;
        public int cell;          // ボロノイのセル番号(種の番号)。ボロノイ以外は -1
        public int[] neighbors;   // 切り口を共有している(材料がつながっている)隣のセルの番号。ボロノイ以外は null
                                  // 欠ける壊れ方で、残るセルを塊にまとめるのに使う(VoronoiFractureTask.Complete)
        public ConvexCell[] convexCells; // ボロノイの破片の形を凸の塊の集まりとして覚えたもの(次に割る時に使う)。ボロノイ以外は null
        public Mesh[] colliders;         // 凸の塊ごとの当たり判定(cook 前)。null なら見た目のメッシュから1つ作る(ガラス・予備の塊)

        public FracturePiece(Mesh mesh, Vector3 center, float volume)
        {
            this.mesh = mesh;
            this.center = center;
            this.volume = volume;
            cell = -1;
            neighbors = null;
            convexCells = null;
            colliders = null;
        }
    }
}
