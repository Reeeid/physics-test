using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Profiling;
using UnityEngine;
using VContainer;
using ChaosHotel.Physics.Damage;
using ChaosHotel.Physics.Grab;
using ChaosHotel.Physics.Structure;

namespace ChaosHotel.Physics.Fracture
{
    // 体力(Health)が0になったら破片に分解する。体力を減らすのは ImpactDamage(衝突で吸収したエネルギー)など
    // 体力の単位はエネルギー(J)で、満タンの値は「割れるのに必要なエネルギー」= 素材の靭性 × 体積^(2/3)(autoHealth)。
    // 体力を0にした一撃の余り(DamageInfo.overkill)が大きいほど細かく割れ、その一部が破片の運動エネルギーになる
    // 素材の chipping が有効なら、全体は砕けずに衝突点の周りだけが欠ける(穴が開く・柱や梁が折れる)。残りは塊として残り、また欠けられる
    // 破片は全てGrabbable。一定以上の大きさの破片は、maxSplitDepth回まではさらに割れる(それ以上は割れない=破片だらけ防止)
    //
    // このクラスは「いつ割れるか」と「元の物体と破片の入れ替え」だけを担当する。割れ方の計算は Fracture フォルダの各クラス:
    //   VoronoiFracture / FractureCellJob … 3Dボロノイで元メッシュを切り出す(木・石)
    //   GlassFracture                    … 2Dボロノイ+押し出し(ガラス)
    //   ChunkFracture                    … 元メッシュが無い物体用の予備
    //   FragmentFactory                  … 破片のGameObject(見た目・当たり判定・物理)を組み立てる
    //   FractureMaterialProfile          … 素材ごとの設定値
    //
    // 割れる処理は3段階で、FractureService が1フレームの時間の予算内で少しずつ進める(StepBreak)。
    // 連鎖崩壊で何十個も同時に割れても、重い処理が同じフレームに集中しないようにするため:
    //   1. 計算中   … ボロノイの切り出しをBurstジョブで計算(ワーカースレッド)。元の物体は普通に動き続ける
    //   2. 下ごしらえ … メッシュを作り(メインスレッド)、当たり判定の cook をジョブで並列に済ませる(ColliderBaker)
    //   3. 入れ替え  … 全破片を同じフレームで一斉に生成し、元の物体を消す(破片がバラバラに遅れて出てこないように)
    // 仕組みの詳細は docs/physics/ を参照
    [RequireComponent(typeof(Health), typeof(ImpactDamage))]
    public class Breakable : MonoBehaviour
    {
        public enum FragmentMaterial { Wood, Glass, Stone }

        public FragmentMaterial fragmentMaterial = FragmentMaterial.Wood;
        [Tooltip("空なら fragmentMaterial に応じた既定値を使う")]
        public FractureMaterialProfile profile;
        [Tooltip("一番強く割れた時の破片の数。ぎりぎり割れた時はこの1/3(最低2)で、余ったエネルギーが大きいほどこの数に近づく")]
        public int fragmentCount = 6;

        [Header("丈夫さ")]
        [Tooltip("体力(Health.maxHealth)を、割れるのに必要なエネルギー(靭性 × 体積^(2/3) × strengthMultiplier)で自動的に決める")]
        public bool autoHealth = true;
        [Tooltip("この物だけ丈夫さを変える倍率(素材のプロファイルを分けずに、柱だけ固くする等)")]
        public float strengthMultiplier = 1f;

        [Tooltip("素材の chipping が有効な時に、この物も欠ける壊れ方をするか(オフなら全体が砕ける)")]
        public bool allowChipping = true;

        [Header("分割")]
        public int maxSplitDepth = 2;      // 元の物体から数えて最大何回まで割れるか
        public float minSplitSize = 0.5f;  // 破片の一番長い辺がこれ以上なら、その破片もさらに割れる
        public float minFragmentVolume = 0.001f; // これより体積が小さい破片は生成しない(既定は10cm角)。ガラスは板なので対象外
        public bool isFragment = false; // ガラスの破片用。trueだと壊れた時に新しい破片を作らず消えるだけになる

        [HideInInspector] public int splitDepth = 0; // この物体が何回目の分割で生まれたか(元の物体は0)

        public bool IsBroken => broken;

        // 割れた・欠けた時(破片と残った塊を生成し、元の物体が消える直前)に呼ばれる。音・エフェクト・スコアなどゲーム側が使う
        //   すでに破片のもの(isFragment)が壊れて消える時も呼ばれる(fragments・remains は空)
        public event Action<Breakable, BreakInfo> Broken;
        // どの Breakable が割れても呼ばれる(全体を見たい側用。Health.AnyDamaged と同じ考え方)
        public static event Action<Breakable, BreakInfo> AnyBroken;

        // ドメインをリロードしない設定では static が前回の Play から残るので、Play の開始時に空にする(Health と同じ)
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            AnyBroken = null;
        }
        // 実際に使う素材設定(プロファイル未設定なら既定値)
        public FractureMaterialProfile Profile => profile != null ? profile : FractureMaterialProfile.GetDefault(fragmentMaterial);

        public Health Health { get { EnsureHealth(); return health; } }

        // 割れるのに必要なエネルギー(J)。autoHealth なら Awake で決めた値、そうでなければ手で設定した最大体力
        // 破片の数を決める時の基準にもなる(余ったエネルギー ÷ これ)
        public float BreakEnergy => Health.maxHealth;

        // 割れるのに必要なエネルギー E_c = 靭性 × V^(2/3) × 倍率。サンプルやエディタのラベルからも使えるよう static にしてある
        // V^(2/3) は大きさ L の物の断面積 L² の目安(詳しくは FractureMaterialProfile.toughness)
        public static float ComputeBreakEnergy(FractureMaterialProfile profile, float volume, float multiplier = 1f) =>
            profile.toughness * Mathf.Pow(Mathf.Max(0f, volume), 2f / 3f) * Mathf.Max(0f, multiplier);

        // StepBreak の結果
        internal enum StepResult
        {
            Waiting,    // ジョブの完了待ち。何もしていない(時間の予算を使っていない)
            Progressed, // 次の段階に進んだ(メインスレッドで重い処理をした)
            Finished,   // 入れ替えが終わった(元の物体は消える)
        }

        enum Stage { None, Computing, Assembling, Baking }

        // 立体テクスチャの座標の基準(このメッシュのローカル座標 → 元の物体の座標)。破片は親が設定する
        // 元の物体は未設定で、割れる時に「ローカル軸・メートル単位」(ローカル座標 × 拡大率)を基準にする
        internal bool hasSolidFrame;
        internal Matrix4x4 localToSolid = Matrix4x4.identity;

        // 破片・欠けて残った塊の形を、凸の塊の集まりとして覚えたもの(親が設定する。座標はこの物のローカル)
        // あれば割る時にメッシュ全体ではなく凸の塊を1個ずつ切る(へこんだ形・穴の開いた形でも切り口と当たり判定が正しくなる)
        internal ConvexCell[] convexCells;
        internal float knownVolume; // 親が計算した正確な体積(0 なら外枠の箱から見積もる)

        bool broken;
        float pendingExcess = -1f;   // 割れる時に余ったエネルギー(J)。負なら不明(ForceBreak など)で、最大の数に割る
        Vector3 pendingLocalImpact;  // 破壊の順番待ちの間に物体が動いても衝突点がずれないよう、ローカル座標で覚えておく
        Vector3 pendingLocalImpulse; // 割った衝突の力積(ローカルの向き)。止まっていた物の破片を押し出すのに使う
        FractureService fractureService; // 破壊の依頼先。シーンにLifetimeScope(RegisterChaosPhysics)が無い時はnull(その場で割れる)
        Health health;
        ImpactDamage impact;

        // 割れる途中の状態。途中で物体が消された時に後片付けするため保持しておく
        Stage stage;
        BreakContext context;
        VoronoiFractureTask pendingTask;   // 1. 計算中のジョブ / 2. 組み立て中
        FractureWorker.Work assemblyWork;  // 2. 専用スレッドでの組み立て
        List<FracturePiece> pendingPieces; // 2. 作り終えた破片のメッシュ(入れ替えまで誰も持っていない)
        List<Mesh[]> pendingColliders;     // 2. 破片ごとの当たり判定用のメッシュ(cook 中。凸の塊ごとに1つ)
        List<FracturePart> pendingParts;   // 2. 欠ける壊れ方で残った塊(当たり判定は pendingColliders と一緒に cook する)
        JobHandle bakeHandle;
        NativeArray<EntityId> bakeIds;

        void Awake()
        {
            EnsureHealth();
            if (autoHealth) ApplyAutoHealth(MeasureVolume());
        }

        // 体力の満タンを、割れるのに必要なエネルギーにする。破片は親が、計算済みの正確な体積で呼び直す
        internal void ApplyAutoHealth(float volume)
        {
            health.maxHealth = ComputeBreakEnergy(Profile, volume, strengthMultiplier);
            health.ResetToFull();
        }

        // 体積の目安 = メッシュの外枠の箱 × 拡大率(箱や板ならぴったり。丸い物は少し大きめに出る)
        float MeasureVolume()
        {
            if (knownVolume > 0f) return knownVolume;
            var meshFilter = GetComponent<MeshFilter>();
            Vector3 size;
            if (meshFilter != null && meshFilter.sharedMesh != null)
                size = Vector3.Scale(meshFilter.sharedMesh.bounds.size, transform.lossyScale);
            else if (TryGetComponent(out Renderer r))
                size = r.bounds.size;
            else
                size = transform.lossyScale;
            return Mathf.Abs(size.x * size.y * size.z);
        }

        // [Inject] で渡されていない時(実行中に Instantiate した物、起動時に非アクティブだった物など)は、
        // ChaosPhysicsServices から拾う。スコープが無いシーンでは null のままで、今まで通りその場で割れる
        void Start()
        {
            ResolveFractureService();
        }

        // VContainerが呼ぶ(シーンに置いたBreakable)。割れて生まれた破片には親が直接呼んで渡す
        // (シーンのオブジェクトはAwakeの順番が決まっていないので、ここでもHealthの準備を確認する)
        [Inject]
        public void Construct(FractureService service, HealthService healthService)
        {
            fractureService = service;
            EnsureHealth();
            health.Construct(healthService);
        }

        void OnDestroy()
        {
            // 割れる途中でシーン終了などで消された場合、ジョブの完了を待ってからネイティブメモリを解放し、
            // まだ破片に渡していないメッシュも破棄する(リーク防止)
            pendingTask?.Dispose();
            assemblyWork?.Cancel(); // 組み立ての途中で消えた: 結果は捨てる(Mesh はまだ作っていないので破棄する物は無い)
            if (stage == Stage.Baking)
            {
                bakeHandle.Complete();
                if (bakeIds.IsCreated) bakeIds.Dispose();
                if (pendingPieces != null)
                    foreach (var piece in pendingPieces) Destroy(piece.mesh);
                if (pendingColliders != null)
                    foreach (var meshes in pendingColliders)
                        foreach (var mesh in meshes) Destroy(mesh);
                if (pendingParts != null)
                    foreach (var part in pendingParts)
                    {
                        Destroy(part.mesh);
                        foreach (var mesh in part.colliders) Destroy(mesh);
                    }
            }
            if (health != null) health.Died -= OnHealthDepleted;
        }

        // HealthとImpactDamageを取得して、体力が0になったら割れるようにする
        // RequireComponent で必ず付いているので GetComponent だけでよい。AddComponent<Breakable>() した直後(破片)でも、
        // Unity は必須のコンポーネントを先に付けてから Breakable を付けるので、ここで取れる
        void EnsureHealth()
        {
            if (health != null) return;

            health = GetComponent<Health>();
            impact = GetComponent<ImpactDamage>();
            health.Died += OnHealthDepleted;
        }

        // [Inject] で渡されていなければ、共有の参照(ChaosPhysicsServices)から拾う
        void ResolveFractureService()
        {
            if (fractureService == null) fractureService = ChaosPhysicsServices.Fracture;
        }

        // 体力が0になった時、受けたエネルギーをどう使うか
        // 今は「脆い」(割れる)だけ。曲がる・へこむ(鉄などの展性)や、跳ね返す(ゴムなどの弾性)を素材の種類として足す時は、
        // ここで素材の応じ方を分ける(余ったエネルギー info.overkill を、割る代わりに変形や反発に使う)
        void OnHealthDepleted(Health _, DamageInfo info)
        {
            if (!broken) RequestBreak(info.point, info.overkill, info.impulse);
        }

        // 体力に関係なく割る(建物の部材が荷重に耐えられなくなった時など)。すでに割れていれば何もしない
        // excessEnergy は割れるのに使い切れずに余ったエネルギー(J)。負(省略)なら fragmentCount の数に割り、破片は弾かない
        // impulse はぶつかってきた物の力積(N·s、この物が押される向き)。止まっている物なら、その一部で衝突点の近くの破片を押し出す
        public void ForceBreak(Vector3 worldPoint, float excessEnergy = -1f, Vector3 impulse = default)
        {
            if (broken) return;
            RequestBreak(worldPoint, excessEnergy, impulse);
        }

        // その場では割らず、FractureServiceに依頼する(1フレームに処理する件数を制限して、連鎖崩壊でも固まらないように)
        void RequestBreak(Vector3 impactPoint, float excessEnergy, Vector3 impulse)
        {
            broken = true; // 順番待ちの間に何度も依頼しないように
            pendingExcess = excessEnergy;
            pendingLocalImpact = transform.InverseTransformPoint(impactPoint);
            pendingLocalImpulse = transform.InverseTransformDirection(impulse); // 向きも順番待ちの間の回転についていく(大きさはそのまま)

            ResolveFractureService(); // Start より前に割れた場合(生成した直後に ForceBreak された等)にも拾えるように
            if (fractureService != null) fractureService.Request(this);
            else BeginBreak(); // サービスが無いシーンでは順番待ちせずにすぐ始める
        }

        // FractureServiceから順番が回ってきた時に呼ばれる。割れる処理を始める(以降は StepBreak で進める)
        internal void BeginBreak()
        {
            if (isFragment)
            {
                // すでに破片のものがもう一度壊れた場合は、新しい破片は作らずただ消える
                RaiseBroken(new BreakInfo
                {
                    impactPoint = transform.TransformPoint(pendingLocalImpact),
                    impulse = transform.TransformDirection(pendingLocalImpulse),
                    excessEnergy = Mathf.Max(0f, pendingExcess),
                    volume = knownVolume,
                    profile = Profile,
                    fragments = Array.Empty<GameObject>(),
                    remains = Array.Empty<GameObject>(),
                });
                Destroy(gameObject);
                return;
            }

            Vector3 impactPoint = transform.TransformPoint(pendingLocalImpact); // 順番待ちの間に動いた分も反映した今の衝突点

            var baseRenderer = GetComponent<Renderer>();
            Material baseMaterial = baseRenderer != null ? baseRenderer.sharedMaterial : null;
            // 中心はピボットではなく見た目の中心
            Bounds bounds = baseRenderer != null ? baseRenderer.bounds : new Bounds(transform.position, Vector3.one * 0.5f);
            float volume = knownVolume > 0f ? knownVolume : bounds.size.x * bounds.size.y * bounds.size.z;

            var settings = Profile.ToSettings();
            settings.density = GetEffectiveDensity(volume, settings.density);
            int count = FragmentCountFor(pendingExcess);

            // 立体テクスチャの座標の基準: 割れた瞬間のワールド座標 → 元の物体の座標
            // 元の物体は「ローカル軸・メートル単位」。拡大率を掛け戻すので、引き伸ばした箱でも模様の大きさが揃う
            Matrix4x4 solidFrame = hasSolidFrame ? localToSolid : Matrix4x4.Scale(transform.lossyScale);

            context = new BreakContext
            {
                settings = settings,
                baseMaterial = baseMaterial,
                impactPoint = impactPoint,
                positionAtBreak = transform.position,
                rotationAtBreak = transform.rotation,
                volumeAtBreak = volume,
                excessEnergy = Mathf.Max(0f, pendingExcess),
                impulse = transform.TransformDirection(pendingLocalImpulse),
                chipRadius = ChipRadius(settings, bounds),
                worldToSolid = solidFrame * transform.worldToLocalMatrix,
            };

            var meshFilter = GetComponent<MeshFilter>();
            Mesh sourceMesh = meshFilter != null ? meshFilter.sharedMesh : null;

            if (settings.pattern == FractureMaterialProfile.BreakPattern.GlassPanel || sourceMesh == null)
            {
                // ガラス(2Dの計算)と予備の塊(箱分割+ゴツゴツ塊。元メッシュの情報自体が無い物)は軽いので、
                // 計算はその場で済ませて、下ごしらえの段階から始める
                var pieces = settings.pattern == FractureMaterialProfile.BreakPattern.GlassPanel
                    ? GlassFracture.Build(impactPoint, bounds, count)
                    : ChunkFracture.Build(impactPoint, bounds, count, settings.jitter);
                // ジョブを通らないので、立体テクスチャの座標はここで書く(破片のメッシュはワールド軸・破片の中心が原点)
                foreach (var piece in pieces)
                    FractureMeshUtility.WriteSolidCoords(piece.mesh, context.worldToSolid * Matrix4x4.Translate(piece.center));
                StartBaking(pieces);
            }
            else
            {
                // ボロノイで割る。重いので計算はワーカースレッドで複数フレームかけ、計算中も元の物体は普通に動き続ける(空中で止まらない)
                // 欠ける時は、外れる範囲の周りに種を集める(穴の縁が細かくなるよう、最低8個)
                var seeds = context.chipRadius > 0f
                    ? VoronoiFracture.GenerateChipSeeds(impactPoint, bounds, Mathf.Max(count, 8), context.chipRadius)
                    : VoronoiFracture.GenerateSeeds(impactPoint, bounds, count);
                pendingTask = new VoronoiFractureTask();
                Vector3 grain = VoronoiFracture.GetGrainAxis(transform, sourceMesh);
                if (convexCells != null && convexCells.Length > 0)
                {
                    List<NativeArray<FractureVertex>> sources;
                    using (ToWorldMarker.Auto()) sources = ConvexCellsToWorld();
                    // 凸の塊を1個ずつ切る。欠ける時は、衝突点から LocalSliceScale × 欠ける半径 に掛かる塊だけを切り、遠い塊はそのまま通す
                    float sliceRadius = context.chipRadius > 0f ? context.chipRadius * LocalSliceScale : 0f;
                    using (ScheduleMarker.Auto())
                        pendingTask.Schedule(sources, seeds, bounds, grain, settings.grainStretch, impactPoint, sliceRadius);
                }
                else
                {
                    using (ScheduleMarker.Auto())
                        pendingTask.Schedule(FractureMeshUtility.GetWorldVertices(transform, sourceMesh), sourceMesh.triangles, seeds, bounds,
                            grain, settings.grainStretch);
                }
                stage = Stage.Computing;
            }

            // 以降の段階を進めてもらう。サービスが無いシーンでは、自分のコルーチンで毎フレーム進める
            if (fractureService != null) fractureService.TrackInFlight(this);
            else StartCoroutine(StepUntilFinished());
        }

        // 覚えている凸の塊を、今の姿勢のワールド座標の三角形にする(ジョブの入力。所有権はタスクに渡す)
        List<NativeArray<FractureVertex>> ConvexCellsToWorld()
        {
            // transform.TransformPoint を頂点ごとに呼ぶとエンジンとの行き来で遅いので、行列を1回だけ取って計算する
            Matrix4x4 toWorld = transform.localToWorldMatrix;
            var result = new List<NativeArray<FractureVertex>>(convexCells.Length);
            foreach (var cell in convexCells)
            {
                var array = new NativeArray<FractureVertex>(cell.triangles, Allocator.Persistent);
                for (int i = 0; i < array.Length; i++)
                {
                    var v = array[i];
                    v.position = toWorld.MultiplyPoint3x4(v.position);
                    v.normal = toWorld.MultiplyVector(v.normal); // 破片は拡大縮小しないので回転だけになる
                    array[i] = v;
                }
                result.Add(array);
            }
            return result;
        }

        // 欠ける範囲の半径。0 なら欠けずに全体が砕ける
        //   r = chipRadiusScale × V^(1/3) × √(1 + x)   x = 余り ÷ 割れるのに必要なエネルギー
        // 新しくできる面の面積(πr²)× 靭性 が、受けたエネルギー(割れるエネルギー + 余り)に比例する、という見積もり。
        // 割れるエネルギー自体が 靭性 × V^(2/3) なので、両辺を比べると r ∝ V^(1/3) × √(1 + x) になる
        // r が外形の対角線の半分以上(物体をほぼ覆う)なら欠けるのではなく全体が砕ける。余りが不明(ForceBreak)の時も砕ける
        float ChipRadius(FractureSettings settings, Bounds bounds)
        {
            if (!settings.chipping || !allowChipping || pendingExcess < 0f) return 0f;
            float breakEnergy = BreakEnergy;
            float x = breakEnergy > 0f ? pendingExcess / breakEnergy : 1000f;
            float r = settings.chipRadiusScale * Mathf.Pow(MeasureVolume(), 1f / 3f) * Mathf.Sqrt(1f + Mathf.Min(x, 1000f));
            return r < bounds.extents.magnitude ? r : 0f;
        }

        // 破片の数を、割れるのに使い切れずに余ったエネルギーで決める(強く当たるほど細かく割れる)
        //   x = 余り ÷ 割れるのに必要なエネルギー(ぎりぎり割れたら 0、必要な分の倍を受けたら 1)
        //   数 = 最小数 × (1 + x)^1.5  を [最小数, fragmentCount] に収める。最小数 = fragmentCount の1/3(最低2)
        // 1.5乗は「新しくできる面積 ∝ 破片の数^(1/3)」の逆から来る目安で、余りが増えるほど急に細かくなる
        // 余りが不明(ForceBreak で数を指定しない時)は fragmentCount
        int FragmentCountFor(float excessEnergy)
        {
            int max = Mathf.Max(2, fragmentCount);
            if (excessEnergy < 0f) return max;
            int min = Mathf.Max(2, Mathf.CeilToInt(max / 3f));
            float breakEnergy = BreakEnergy;
            float x = breakEnergy > 0f ? excessEnergy / breakEnergy : (excessEnergy > 0f ? float.MaxValue : 0f);
            float n = min * Mathf.Pow(1f + Mathf.Min(x, 1000f), 1.5f);
            return Mathf.Clamp(Mathf.RoundToInt(n), min, max);
        }

        // 欠ける時に切り直す範囲(欠ける半径の何倍か)。種は欠ける半径の 1.5 倍の球に散らすので、その倍を取る
        //   これより遠い凸の塊は切らずに前回の形のまま残す(大きな物を何度も欠けさせても、組み立てが当たった所の分だけで済む)
        const float LocalSliceScale = 3f;

        // プロファイラの目印(割れる処理のどの段階が重いかを見分ける)
        static readonly ProfilerMarker ToWorldMarker = new ProfilerMarker("Chaos.Breakable.ToWorld");
        static readonly ProfilerMarker ScheduleMarker = new ProfilerMarker("Chaos.Breakable.Schedule");
        static readonly ProfilerMarker CompleteMarker = new ProfilerMarker("Chaos.Breakable.Complete");
        static readonly ProfilerMarker BakeMarker = new ProfilerMarker("Chaos.Breakable.StartBaking");
        static readonly ProfilerMarker SpawnMarker = new ProfilerMarker("Chaos.Breakable.Spawn");

        // 割れる処理を1段階だけ進める。ジョブがまだ終わっていなければ何もしない
        // FractureService が、1フレームの時間の予算内で呼ぶ(1回の呼び出しで重い処理は1段階分だけ)
        internal StepResult StepBreak()
        {
            switch (stage)
            {
                case Stage.Computing:
                    if (!pendingTask.IsCompleted) return StepResult.Waiting;
                    VoronoiFractureTask.ChipRequest? chip = null;
                    if (context.chipRadius > 0f)
                        chip = new VoronoiFractureTask.ChipRequest { impactPoint = context.impactPoint, radius = context.chipRadius };
                    // ジョブの結果を写して(メイン)、組み立ては専用スレッドに頼む(島に分け、破片・塊の形と頂点の配列を作る)
                    using (CompleteMarker.Auto())
                        pendingTask.BeginAssembly(context.volumeAtBreak, minFragmentVolume, context.worldToSolid, chip);
                    assemblyWork = FractureWorker.Run(pendingTask.Assemble);
                    stage = Stage.Assembling;
                    return StepResult.Progressed;

                case Stage.Assembling:
                {
                    if (!assemblyWork.IsDone) return StepResult.Waiting;
                    var work = assemblyWork;
                    var task = pendingTask;
                    assemblyWork = null;
                    pendingTask = null;
                    if (work.Error != null)
                    {
                        // 組み立てで例外: 割れずにそのまま残す(また割れられるように戻す)
                        Debug.LogException(work.Error, this);
                        stage = Stage.None;
                        broken = false;
                        return StepResult.Finished;
                    }
                    // 配列から Mesh を作って(メイン)、当たり判定の下ごしらえを始める
                    using (CompleteMarker.Auto()) task.FinishAssembly();
                    using (BakeMarker.Auto()) StartBaking(task.Pieces, task.Parts);
                    return StepResult.Progressed;
                }

                case Stage.Baking:
                    if (!bakeHandle.IsCompleted) return StepResult.Waiting;
                    bakeHandle.Complete();
                    bakeIds.Dispose();

                    // 全部そろってから、元の物体と破片を同じフレームで一斉に入れ替える
                    List<GameObject> fragments, remains;
                    using (SpawnMarker.Auto())
                    {
                        fragments = SpawnPieces(pendingPieces, pendingColliders, context);
                        remains = pendingParts != null && pendingParts.Count > 0 ? SpawnParts(pendingParts, context) : new List<GameObject>();
                    }
                    Quaternion moved = transform.rotation * Quaternion.Inverse(context.rotationAtBreak); // 割れる計算の間に回った分
                    RaiseBroken(new BreakInfo
                    {
                        impactPoint = transform.position + moved * (context.impactPoint - context.positionAtBreak),
                        impulse = moved * context.impulse,
                        excessEnergy = context.excessEnergy,
                        volume = context.volumeAtBreak,
                        profile = Profile,
                        fragments = fragments,
                        remains = remains,
                    });
                    pendingPieces = null; // 破片に渡したので、OnDestroy で破棄しないように
                    pendingColliders = null;
                    pendingParts = null;
                    stage = Stage.None;
                    Destroy(gameObject);
                    return StepResult.Finished;

                default:
                    return StepResult.Finished;
            }
        }

        // 当たり判定用のメッシュを作って、cook をジョブで始める(入れ替えのフレームで重い計算をしないように)
        void StartBaking(List<FracturePiece> pieces, List<FracturePart> parts = null)
        {
            pendingPieces = pieces;
            pendingParts = parts;
            pendingColliders = new List<Mesh[]>(pieces.Count);
            var toBake = new List<Mesh>();
            foreach (var piece in pieces)
            {
                // ボロノイの破片は凸の塊ごとの当たり判定を作ってある。ガラス・予備の塊は見た目のメッシュから1つ作る
                var meshes = piece.colliders ?? new[] { FractureMeshUtility.BuildInsetColliderMesh(piece.mesh) };
                pendingColliders.Add(meshes);
                toBake.AddRange(meshes);
            }

            // 残った塊の当たり判定(凸の塊ごと)も、破片と一緒に cook する
            if (parts != null)
                foreach (var part in parts) toBake.AddRange(part.colliders);
            bakeHandle = ColliderBaker.Schedule(toBake, out bakeIds);
            stage = Stage.Baking;
        }

        // サービスが無いシーン用: 毎フレーム1段階ずつ進める
        IEnumerator StepUntilFinished()
        {
            while (StepBreak() != StepResult.Finished)
                yield return null;
        }

        // 元オブジェクトにRigidbodyがあれば、その質量÷体積を密度として使う(無ければ素材の既定密度)
        float GetEffectiveDensity(float volume, float fallback)
        {
            var rb = GetComponent<Rigidbody>();
            if (rb != null && volume > 0.0001f)
                return rb.mass / volume;
            return fallback;
        }

        // 1回の破壊で共通の情報
        struct BreakContext
        {
            public FractureSettings settings;
            public Material baseMaterial;   // 元の物体のマテリアル(破片用の複製は入れ替える時に作る)
            public Vector3 impactPoint;
            public Vector3 positionAtBreak; // 割れた瞬間の位置と向き。破片の計算はこの姿勢で行う
            public Quaternion rotationAtBreak;
            public float volumeAtBreak;     // 子の分割数を体積比で決めるのに使う
            public float excessEnergy;      // 割れるのに使い切れずに余ったエネルギー(J)。一部が破片の運動エネルギーになる
            public Vector3 impulse;         // 割った衝突の力積(割れた瞬間のワールドの向き)。止まっていた物なら一部を破片に渡す
            public float chipRadius;        // 欠ける範囲の半径。0 なら全体が砕ける
            public Matrix4x4 worldToSolid;  // 割れた瞬間のワールド座標 → 元の物体の座標(立体テクスチャ用)
        }

        // 計算済みの破片を生成して、元の物体と入れ替える
        // 計算は割れた瞬間の姿勢で行っているので、その後に移動・回転した分を破片に反映する(同じフレームなら変化なし)
        List<GameObject> SpawnPieces(List<FracturePiece> pieces, List<Mesh[]> colliders, BreakContext context)
        {
            var spawned = new List<GameObject>(pieces.Count);
            Quaternion deltaRotation = transform.rotation * Quaternion.Inverse(context.rotationAtBreak);
            Vector3 MoveToNow(Vector3 p) => transform.position + deltaRotation * (p - context.positionAtBreak);

            var rb = GetComponent<Rigidbody>();
            bool moving = rb != null && !rb.isKinematic;
            Vector3 impactNow = MoveToNow(context.impactPoint);

            // 全破片で共有するマテリアル。生成中は自分でも参照を持っておき、最後に手放す
            // (破片が1つもできなかった場合も、ここで破棄される)
            var material = FragmentFactory.CreateMaterial(context.settings, context.baseMaterial);
            material.Retain();

            // 余ったエネルギーを、衝突点に近い破片ほど多く配って弾く速度にする(全破片の取り分を先に決める必要があるのでまとめて計算)
            int n = pieces.Count;
            var centers = new Vector3[n];
            var masses = new float[n];
            var kicks = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                centers[i] = MoveToNow(pieces[i].center);
                masses[i] = FragmentFactory.FragmentMass(context.settings.density, pieces[i].volume);
            }
            FragmentFactory.EnergyKick(context.settings, impactNow, context.excessEnergy, centers, masses, kicks);
            // 止まっていた物(壁・柱)は、ぶつかってきた物の運動量の一部で衝突点の近くの破片を押し出す(動いていた物は本体が受け取り済み)
            if (!moving)
                FragmentFactory.MomentumKick(context.settings, impactNow, deltaRotation * context.impulse, centers, masses, kicks,
                    context.chipRadius * 1.5f);

            for (int i = 0; i < n; i++)
            {
                var piece = pieces[i];
                Vector3 centerNow = centers[i];
                var fragment = FragmentFactory.Create(new FragmentFactory.Spawn
                {
                    settings = context.settings,
                    material = material,
                    interiorMaterial = context.settings.interiorMaterial,
                    mesh = piece.mesh,
                    colliderMeshes = colliders[i],
                    position = centerNow,
                    rotation = deltaRotation,
                    volume = piece.volume,
                    mass = masses[i],
                    kick = kicks[i],
                    // 回転しながら動いてる物は場所によって速度が違うので、破片の位置での速度を引き継ぐ
                    velocity = moving ? rb.GetPointVelocity(centerNow) : Vector3.zero,
                    angularVelocity = moving ? rb.angularVelocity : Vector3.zero,
                });
                fragment.GetComponent<FragmentResources>().TrackAsDebris(fractureService); // 破片数の上限に数える
                ConfigureChild(fragment, piece, context);
                spawned.Add(fragment);
            }

            material.Release();
            return spawned;
        }

        // 欠ける壊れ方で残った塊を生成する(元の物体の代わりとして、同じ名前・レイヤーで残る)
        //   ・建物の部材(StructuralMember)だった → 塊も部材にして、構造グラフで元の部材と置き換える。立つか落ちるかはグラフが決める
        //     (穴の開いた壁はそのまま立ち、折れた柱の上半分や、片側だけに載った梁の片割れは落ちる)
        //   ・動いていた物 → 塊も全部動く(元の速度を引き継ぐ)
        //   ・動かない物(Rigidbody 無し・Kinematic) → 一番下の塊だけがその場に残り、他は落ちる(支えの情報が無いので、下にある物が立っていた所とみなす)
        // 塊は同じ物の続きなので、分割回数(splitDepth)は増やさない。一番長い辺が minSplitSize 未満になったら、もう欠けない
        List<GameObject> SpawnParts(List<FracturePart> parts, BreakContext context)
        {
            var spawned = new List<GameObject>(parts.Count);
            Quaternion deltaRotation = transform.rotation * Quaternion.Inverse(context.rotationAtBreak);
            Vector3 MoveToNow(Vector3 p) => transform.position + deltaRotation * (p - context.positionAtBreak);

            var rb = GetComponent<Rigidbody>();
            var member = GetComponent<StructuralMember>();
            bool structural = member != null && !member.IsDetached && member.Service != null;
            bool moving = rb != null && !rb.isKinematic && !structural;

            // 動かない物の中で、その場に残す塊(一番下にある物)
            int anchoredIndex = -1;
            if (!moving && !structural)
            {
                float lowest = float.MaxValue;
                for (int i = 0; i < parts.Count; i++)
                {
                    float bottom = parts[i].center.y - parts[i].mesh.bounds.extents.y;
                    if (bottom < lowest) { lowest = bottom; anchoredIndex = i; }
                }
            }

            var material = FragmentFactory.CreateMaterial(context.settings, context.baseMaterial);
            material.Retain();
            var newMembers = new List<StructuralMember>();
            var outer = material.Material;
            var interior = context.settings.interiorMaterial != null ? context.settings.interiorMaterial : outer;

            for (int i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                Vector3 centerNow = MoveToNow(part.center);
                var go = new GameObject(name);
                spawned.Add(go);
                go.layer = gameObject.layer;
                go.tag = gameObject.tag;
                go.transform.SetParent(transform.parent, true);
                go.transform.SetPositionAndRotation(centerNow, deltaRotation);

                go.AddComponent<MeshFilter>().sharedMesh = part.mesh;
                go.AddComponent<MeshRenderer>().sharedMaterials = new[] { outer, interior };
                foreach (var colliderMesh in part.colliders)
                {
                    var c = go.AddComponent<MeshCollider>();
                    c.convex = true; // 動く Rigidbody で使えるよう凸。へこんだ形はセルごとの凸を複数並べて表す
                    c.cookingOptions = ColliderBaker.Options;
                    c.sharedMesh = colliderMesh;
                }
                go.AddComponent<FragmentResources>().Init(part.mesh, part.colliders, material);

                bool anchored = i == anchoredIndex;
                if (structural || moving || !anchored || rb != null)
                {
                    var body = go.AddComponent<Rigidbody>();
                    body.mass = FragmentFactory.FragmentMass(context.settings.density, part.volume);
                    if (rb != null) { body.linearDamping = rb.linearDamping; body.angularDamping = rb.angularDamping; }
                    body.isKinematic = structural || anchored; // 部材は StructuralMember が支えを失うまで止めておく
                    if (moving)
                    {
                        body.linearVelocity = rb.GetPointVelocity(centerNow);
                        body.angularVelocity = rb.angularVelocity;
                    }
                }
                if (!structural && !anchored) go.AddComponent<Grabbable>(); // 落ちる塊は拾える

                if (structural)
                {
                    var newMember = go.AddComponent<StructuralMember>();
                    newMember.isAnchor = member.isAnchor;
                    newMember.pullable = member.pullable;
                    newMember.collapse = member.collapse;
                    newMember.showGizmo = member.showGizmo;
                    newMember.PrepareAsReplacement(member.Service);
                    newMembers.Add(newMember);
                }

                // まだ大きい塊は、また欠けられる(同じ物の続きなので分割回数は増やさない)
                Vector3 size = part.mesh.bounds.size;
                if (Mathf.Max(size.x, Mathf.Max(size.y, size.z)) >= minSplitSize)
                {
                    var child = go.AddComponent<Breakable>();
                    child.fragmentMaterial = fragmentMaterial;
                    child.profile = profile;
                    child.fragmentCount = fragmentCount;
                    child.maxSplitDepth = maxSplitDepth;
                    child.minSplitSize = minSplitSize;
                    child.splitDepth = splitDepth;
                    child.minFragmentVolume = minFragmentVolume;
                    child.allowChipping = allowChipping;
                    child.hasSolidFrame = true;
                    child.localToSolid = context.worldToSolid * Matrix4x4.Translate(part.center);
                    child.convexCells = part.convexCells;
                    child.knownVolume = part.volume;
                    // 欠けた直後に、飛び出す破片が当たってすぐまた欠けないよう、少しだけ衝撃を無視する
                    CopyDamageSettingsTo(child, 0.3f, part.volume);
                }
                else if (!structural && !anchored)
                {
                    go.GetComponent<FragmentResources>().TrackAsDebris(fractureService); // 小さくなった塊は破片と同じ扱い
                }
            }

            material.Release();

            // 構造グラフで、元の部材を残った塊に置き換える(同じフレームで。間に「支えを失った」判定が挟まらないように)
            if (structural) member.Service.Replace(member, newMembers);
            return spawned;
        }

        // 購読者の例外で割れる処理(元の物体の破棄など)が止まらないようにする
        void RaiseBroken(BreakInfo info)
        {
            try { Broken?.Invoke(this, info); } catch (Exception e) { Debug.LogException(e, this); }
            try { AnyBroken?.Invoke(this, info); } catch (Exception e) { Debug.LogException(e, this); }
        }

        // 破片がさらに割れるかどうかを決めて、割れるならBreakableを付ける
        void ConfigureChild(GameObject fragment, FracturePiece piece, BreakContext context)
        {
            Mesh mesh = piece.mesh;
            if (context.settings.pattern == FractureMaterialProfile.BreakPattern.GlassPanel)
            {
                // ガラスの破片はもう一度強い衝撃を受けると消える(isFragment=trueなので新しい破片は作らない)
                var glassChild = fragment.AddComponent<Breakable>();
                glassChild.fragmentMaterial = fragmentMaterial;
                glassChild.profile = profile;
                glassChild.isFragment = true;
                CopyDamageSettingsTo(glassChild, 1f, piece.volume);
                return;
            }

            // 大きい破片は、まだ分割回数に余裕があればさらに割れるようにする(小さい破片や分割しすぎた物は割れない)
            int childDepth = splitDepth + 1;
            Vector3 size = mesh.bounds.size;
            float longestSide = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            if (childDepth >= maxSplitDepth || longestSide < minSplitSize) return;

            var child = fragment.AddComponent<Breakable>();
            child.fragmentMaterial = fragmentMaterial;
            child.profile = profile;
            // 分割数は体積比で決める。大きい塊ほど細かく、小さめの塊は少なく割れる
            // (√をとるのは、体積比そのままだと大半の破片が最低値の2に張り付いてしまうため)
            float volumeRatio = context.volumeAtBreak > 0f ? Mathf.Clamp01(piece.volume / context.volumeAtBreak) : 0.5f;
            child.fragmentCount = Mathf.Clamp(Mathf.RoundToInt(fragmentCount * Mathf.Sqrt(volumeRatio)), 2, fragmentCount);
            child.maxSplitDepth = maxSplitDepth;
            child.minSplitSize = minSplitSize;
            child.splitDepth = childDepth;
            child.minFragmentVolume = minFragmentVolume;
            // 立体テクスチャの基準を引き継ぐ。破片のメッシュは「割れた瞬間のワールド軸、破片の中心が原点」なので、
            // 破片のローカル座標 → 割れた瞬間のワールド座標(中心を足す)→ 元の物体の座標
            child.hasSolidFrame = true;
            child.localToSolid = context.worldToSolid * Matrix4x4.Translate(piece.center);
            child.convexCells = piece.convexCells; // へこんだ破片でも、次に割る時に凸の塊ごとに切れるように
            child.knownVolume = piece.volume;
            // 大きい破片は落ちて地面に当たった時に砕けてほしいので、生成直後の無視時間は短くする
            // (長いと、すぐ着地した破片が割れずに転がるだけになる)
            CopyDamageSettingsTo(child, 0.15f, piece.volume);
        }

        // 破片に体力の設定を引き継ぎ、満タンの状態で始める。破片も同じサービスに破壊・回復を依頼する
        // autoHealth なら破片は自分の体積から割れるエネルギーを決め直す(小さい破片ほど少ないエネルギーで割れる)。
        // 自然回復の速さは「満タンまでの時間」が親と同じになるよう、最大体力の比で縮める
        void CopyDamageSettingsTo(Breakable child, float graceTime, float childVolume)
        {
            var childHealth = child.Health;
            child.autoHealth = autoHealth;
            child.strengthMultiplier = strengthMultiplier;
            if (autoHealth) child.ApplyAutoHealth(childVolume);
            else childHealth.maxHealth = health.maxHealth;
            float ratio = health.maxHealth > 0f ? childHealth.maxHealth / health.maxHealth : 1f;
            childHealth.regenPerSecond = health.regenPerSecond * ratio;
            childHealth.regenDelay = health.regenDelay;
            childHealth.ResetToFull();

            var childImpact = child.GetComponent<ImpactDamage>();
            childImpact.damageThreshold = impact.damageThreshold;
            childImpact.damageScale = impact.damageScale;
            childImpact.instantKillEnergy = impact.instantKillEnergy;
            childImpact.spawnGraceTime = graceTime;

            child.Construct(fractureService, health.Service);
        }
    }
}
