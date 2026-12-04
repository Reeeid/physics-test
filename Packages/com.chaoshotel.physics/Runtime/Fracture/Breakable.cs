using System.Collections;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;
using VContainer;
using ChaosHotel.Physics.Damage;

namespace ChaosHotel.Physics.Fracture
{
    // 体力(Health)が0になったら破片に分解する。体力を減らすのは ImpactDamage(衝突の衝撃)など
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
        public int fragmentCount = 6; // 何個の破片に割るか(Inspectorで調整可能)
        public int maxSplitDepth = 2;      // 元の物体から数えて最大何回まで割れるか
        public float minSplitSize = 0.5f;  // 破片の一番長い辺がこれ以上なら、その破片もさらに割れる
        public float minFragmentVolume = 0.001f; // これより体積が小さい破片は生成しない(既定は10cm角)。ガラスは板なので対象外
        public bool isFragment = false; // ガラスの破片用。trueだと壊れた時に新しい破片を作らず消えるだけになる

        [HideInInspector] public int splitDepth = 0; // この物体が何回目の分割で生まれたか(元の物体は0)

        public bool IsBroken => broken;
        // 実際に使う素材設定(プロファイル未設定なら既定値)
        public FractureMaterialProfile Profile => profile != null ? profile : FractureMaterialProfile.GetDefault(fragmentMaterial);

        public Health Health { get { EnsureHealth(); return health; } }

        // StepBreak の結果
        internal enum StepResult
        {
            Waiting,    // ジョブの完了待ち。何もしていない(時間の予算を使っていない)
            Progressed, // 次の段階に進んだ(メインスレッドで重い処理をした)
            Finished,   // 入れ替えが終わった(元の物体は消える)
        }

        enum Stage { None, Computing, Baking }

        // 立体テクスチャの座標の基準(このメッシュのローカル座標 → 元の物体の座標)。破片は親が設定する
        // 元の物体は未設定で、割れる時に「ローカル軸・メートル単位」(ローカル座標 × 拡大率)を基準にする
        internal bool hasSolidFrame;
        internal Matrix4x4 localToSolid = Matrix4x4.identity;

        bool broken;
        Vector3 pendingLocalImpact;  // 破壊の順番待ちの間に物体が動いても衝突点がずれないよう、ローカル座標で覚えておく
        FractureService fractureService; // 破壊の依頼先。シーンにLifetimeScope(RegisterChaosPhysics)が無い時はnull(その場で割れる)
        Health health;
        ImpactDamage impact;

        // 割れる途中の状態。途中で物体が消された時に後片付けするため保持しておく
        Stage stage;
        BreakContext context;
        VoronoiFractureTask pendingTask;   // 1. 計算中のジョブ
        List<FracturePiece> pendingPieces; // 2. 作り終えた破片のメッシュ(入れ替えまで誰も持っていない)
        Mesh[] pendingColliders;           // 2. 当たり判定用のメッシュ(cook 中)
        JobHandle bakeHandle;
        NativeArray<EntityId> bakeIds;

        void Awake()
        {
            EnsureHealth();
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
            if (stage == Stage.Baking)
            {
                bakeHandle.Complete();
                if (bakeIds.IsCreated) bakeIds.Dispose();
                if (pendingPieces != null)
                    foreach (var piece in pendingPieces) Destroy(piece.mesh);
                if (pendingColliders != null)
                    foreach (var mesh in pendingColliders) Destroy(mesh);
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

        void OnHealthDepleted(Health _, DamageInfo info)
        {
            if (!broken) RequestBreak(info.point);
        }

        // 体力に関係なく割る(建物の部材が荷重に耐えられなくなった時など)。すでに割れていれば何もしない
        public void ForceBreak(Vector3 worldPoint)
        {
            if (broken) return;
            RequestBreak(worldPoint);
        }

        // その場では割らず、FractureServiceに依頼する(1フレームに処理する件数を制限して、連鎖崩壊でも固まらないように)
        void RequestBreak(Vector3 impactPoint)
        {
            broken = true; // 順番待ちの間に何度も依頼しないように
            pendingLocalImpact = transform.InverseTransformPoint(impactPoint);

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
                Destroy(gameObject);
                return;
            }

            Vector3 impactPoint = transform.TransformPoint(pendingLocalImpact); // 順番待ちの間に動いた分も反映した今の衝突点

            var baseRenderer = GetComponent<Renderer>();
            Material baseMaterial = baseRenderer != null ? baseRenderer.sharedMaterial : null;
            // 中心はピボットではなく見た目の中心
            Bounds bounds = baseRenderer != null ? baseRenderer.bounds : new Bounds(transform.position, Vector3.one * 0.5f);
            float volume = bounds.size.x * bounds.size.y * bounds.size.z;

            var settings = Profile.ToSettings();
            settings.density = GetEffectiveDensity(volume, settings.density);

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
                worldToSolid = solidFrame * transform.worldToLocalMatrix,
            };

            var meshFilter = GetComponent<MeshFilter>();
            Mesh sourceMesh = meshFilter != null ? meshFilter.sharedMesh : null;

            if (settings.pattern == FractureMaterialProfile.BreakPattern.GlassPanel || sourceMesh == null)
            {
                // ガラス(2Dの計算)と予備の塊(箱分割+ゴツゴツ塊。元メッシュの情報自体が無い物)は軽いので、
                // 計算はその場で済ませて、下ごしらえの段階から始める
                var pieces = settings.pattern == FractureMaterialProfile.BreakPattern.GlassPanel
                    ? GlassFracture.Build(impactPoint, bounds, Mathf.Max(2, fragmentCount))
                    : ChunkFracture.Build(impactPoint, bounds, fragmentCount, settings.jitter);
                // ジョブを通らないので、立体テクスチャの座標はここで書く(破片のメッシュはワールド軸・破片の中心が原点)
                foreach (var piece in pieces)
                    FractureMeshUtility.WriteSolidCoords(piece.mesh, context.worldToSolid * Matrix4x4.Translate(piece.center));
                StartBaking(pieces);
            }
            else
            {
                // ボロノイで割る。重いので計算はワーカースレッドで複数フレームかけ、計算中も元の物体は普通に動き続ける(空中で止まらない)
                var seeds = VoronoiFracture.GenerateSeeds(impactPoint, bounds, Mathf.Max(2, fragmentCount));
                pendingTask = new VoronoiFractureTask();
                pendingTask.Schedule(
                    FractureMeshUtility.GetWorldVertices(transform, sourceMesh), sourceMesh.triangles, seeds, bounds,
                    VoronoiFracture.GetGrainAxis(transform, sourceMesh), settings.grainStretch);
                stage = Stage.Computing;
            }

            // 以降の段階を進めてもらう。サービスが無いシーンでは、自分のコルーチンで毎フレーム進める
            if (fractureService != null) fractureService.TrackInFlight(this);
            else StartCoroutine(StepUntilFinished());
        }

        // 割れる処理を1段階だけ進める。ジョブがまだ終わっていなければ何もしない
        // FractureService が、1フレームの時間の予算内で呼ぶ(1回の呼び出しで重い処理は1段階分だけ)
        internal StepResult StepBreak()
        {
            switch (stage)
            {
                case Stage.Computing:
                    if (!pendingTask.IsCompleted) return StepResult.Waiting;
                    var pieces = pendingTask.Complete(context.volumeAtBreak, minFragmentVolume, context.worldToSolid);
                    pendingTask = null;
                    StartBaking(pieces);
                    return StepResult.Progressed;

                case Stage.Baking:
                    if (!bakeHandle.IsCompleted) return StepResult.Waiting;
                    bakeHandle.Complete();
                    bakeIds.Dispose();

                    // 全部そろってから、元の物体と破片を同じフレームで一斉に入れ替える
                    SpawnPieces(pendingPieces, pendingColliders, context);
                    pendingPieces = null; // 破片に渡したので、OnDestroy で破棄しないように
                    pendingColliders = null;
                    stage = Stage.None;
                    Destroy(gameObject);
                    return StepResult.Finished;

                default:
                    return StepResult.Finished;
            }
        }

        // 当たり判定用のメッシュを作って、cook をジョブで始める(入れ替えのフレームで重い計算をしないように)
        void StartBaking(List<FracturePiece> pieces)
        {
            pendingPieces = pieces;
            pendingColliders = new Mesh[pieces.Count];
            for (int i = 0; i < pieces.Count; i++)
                pendingColliders[i] = FractureMeshUtility.BuildInsetColliderMesh(pieces[i].mesh);
            bakeHandle = ColliderBaker.Schedule(pendingColliders, out bakeIds);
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
            public Matrix4x4 worldToSolid;  // 割れた瞬間のワールド座標 → 元の物体の座標(立体テクスチャ用)
        }

        // 計算済みの破片を生成して、元の物体と入れ替える
        // 計算は割れた瞬間の姿勢で行っているので、その後に移動・回転した分を破片に反映する(同じフレームなら変化なし)
        void SpawnPieces(List<FracturePiece> pieces, Mesh[] colliders, BreakContext context)
        {
            Quaternion deltaRotation = transform.rotation * Quaternion.Inverse(context.rotationAtBreak);
            Vector3 MoveToNow(Vector3 p) => transform.position + deltaRotation * (p - context.positionAtBreak);

            var rb = GetComponent<Rigidbody>();
            bool moving = rb != null && !rb.isKinematic;
            Vector3 impactNow = MoveToNow(context.impactPoint);

            // 全破片で共有するマテリアル。生成中は自分でも参照を持っておき、最後に手放す
            // (破片が1つもできなかった場合も、ここで破棄される)
            var material = FragmentFactory.CreateMaterial(context.settings, context.baseMaterial);
            material.Retain();

            for (int i = 0; i < pieces.Count; i++)
            {
                var piece = pieces[i];
                Vector3 centerNow = MoveToNow(piece.center);
                var fragment = FragmentFactory.Create(new FragmentFactory.Spawn
                {
                    settings = context.settings,
                    material = material,
                    interiorMaterial = context.settings.interiorMaterial,
                    mesh = piece.mesh,
                    colliderMesh = colliders[i],
                    position = centerNow,
                    rotation = deltaRotation,
                    impactPoint = impactNow,
                    volume = piece.volume,
                    // 回転しながら動いてる物は場所によって速度が違うので、破片の位置での速度を引き継ぐ
                    velocity = moving ? rb.GetPointVelocity(centerNow) : Vector3.zero,
                    angularVelocity = moving ? rb.angularVelocity : Vector3.zero,
                });
                fragment.GetComponent<FragmentResources>().TrackAsDebris(fractureService); // 破片数の上限に数える
                ConfigureChild(fragment, piece, context);
            }

            material.Release();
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
                CopyDamageSettingsTo(glassChild, 1f);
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
            float volumeRatio = context.volumeAtBreak > 0f ? Mathf.Clamp01(size.x * size.y * size.z / context.volumeAtBreak) : 0.5f;
            child.fragmentCount = Mathf.Clamp(Mathf.RoundToInt(fragmentCount * Mathf.Sqrt(volumeRatio)), 2, fragmentCount);
            child.maxSplitDepth = maxSplitDepth;
            child.minSplitSize = minSplitSize;
            child.splitDepth = childDepth;
            child.minFragmentVolume = minFragmentVolume;
            // 立体テクスチャの基準を引き継ぐ。破片のメッシュは「割れた瞬間のワールド軸、破片の中心が原点」なので、
            // 破片のローカル座標 → 割れた瞬間のワールド座標(中心を足す)→ 元の物体の座標
            child.hasSolidFrame = true;
            child.localToSolid = context.worldToSolid * Matrix4x4.Translate(piece.center);
            // 大きい破片は落ちて地面に当たった時に砕けてほしいので、生成直後の無視時間は短くする
            // (長いと、すぐ着地した破片が割れずに転がるだけになる)
            CopyDamageSettingsTo(child, 0.15f);
        }

        // 破片に体力の設定を引き継ぎ、満タンの状態で始める。破片も同じサービスに破壊・回復を依頼する
        void CopyDamageSettingsTo(Breakable child, float graceTime)
        {
            var childHealth = child.Health;
            childHealth.maxHealth = health.maxHealth;
            childHealth.regenPerSecond = health.regenPerSecond;
            childHealth.regenDelay = health.regenDelay;
            childHealth.ResetToFull();

            var childImpact = child.GetComponent<ImpactDamage>();
            childImpact.damageThreshold = impact.damageThreshold;
            childImpact.damageScale = impact.damageScale;
            childImpact.instantKillImpulse = impact.instantKillImpulse;
            childImpact.spawnGraceTime = graceTime;

            child.Construct(fractureService, health.Service);
        }
    }
}
