# API リファレンス

クラスごとの公開 API。仕様は [spec.md](spec.md)、仕組みは [physics/](physics/README.md)。

物理まわりは UPM の埋め込みパッケージ `Packages/com.chaoshotel.physics/` にある。ゲーム側(`Assets/script/`、asmdef `ChaosHotel.Game`)は名前空間なし(グローバル)。

| 場所(パッケージ内) | asmdef | 名前空間 |
|---|---|---|
| `Runtime/` 直下 | ChaosHotel.Physics | `ChaosHotel.Physics` |
| `Runtime/Fracture/` | ChaosHotel.Physics | `ChaosHotel.Physics.Fracture` |
| `Runtime/Health/` | ChaosHotel.Physics | `ChaosHotel.Physics.Damage`(`Health` クラスと同じ名前の名前空間は型と衝突するため) |
| `Runtime/Structure/` | ChaosHotel.Physics | `ChaosHotel.Physics.Structure` |
| `Runtime/Grab/` | ChaosHotel.Physics | `ChaosHotel.Physics.Grab` |
| `Editor/` | ChaosHotel.Physics.Editor(Editor のみ) | `ChaosHotel.Physics.Editor` |
| `Runtime/Grab/InputSystem/` | ChaosHotel.Physics.InputSystem(Input System がある時だけ) | `ChaosHotel.Physics.Grab` |
| `Samples/` | ChaosHotel.Physics.Samples | `ChaosHotel.Physics.Samples` |
| `Tests/Editor/` | ChaosHotel.Physics.Tests(Editor のみ。EditMode テスト) | `ChaosHotel.Physics.Tests` |

### 公開範囲
パッケージの外(友人のプロジェクト・ゲーム側)から使えるのは、部品として付けるコンポーネント・設定・サービスだけ。破壊の計算や構造グラフなどの内部の部品は `internal`(`Runtime/AssemblyInfo.cs` の `InternalsVisibleTo` で、パッケージの Editor・Samples・Tests からは使える)。下の見出しに **(internal)** と付けたものは内部。
- 公開: `Breakable` / `FractureMaterialProfile` / `FractureService` / `FragmentResources` / `FractureShaders`、`Health` / `DamageInfo` / `ImpactDamage` / `HealthService`、`StructuralMember` / `StructureService`、`Grabber` / `GrabberMouseInput` / `Grabbable`、`ChaosPhysicsServices` / `RegisterChaosPhysics`
- サービスの登録・解除(`FractureService.Request` / `RegisterDebris`、`HealthService.Track`、`StructureService.Register` / `Replace` など)と `FragmentResources.Init` / `TrackAsDebris`、`FractureMaterialProfile.ToSettings` も内部(コンポーネントが自分で呼ぶ)

凡例:
- **[Inspector]**: Inspector で設定する public フィールド(括弧内は既定値)
- **[Inject]**: VContainer が呼ぶ
- **[Service]**: VContainer に登録されたサービス(`ITickable`)

---

## 起動・DI

### GameLifetimeScope : LifetimeScope(ゲーム側)
シーンに1つ置く。`builder.RegisterChaosPhysics(physicsSettings)` を呼ぶだけ。
- [Inspector] `physicsSettings`(`ChaosPhysicsSettings`。空なら既定値)

### ChaosPhysicsContainerBuilderExtensions(static、`ChaosHotel.Physics`)
- `RegisterChaosPhysics(this IContainerBuilder, ChaosPhysicsSettings settings = null)`:
  - 設定をインスタンスとして登録する(null なら `ChaosPhysicsSettings.Default`)。サービスはコンストラクタで受け取る
  - `FractureService` / `StructureService` / `HealthService` を `RegisterEntryPoint().AsSelf()` で登録する
  - コンテナができたら `ChaosPhysicsServices` にサービスを置き、シーン内の `Breakable` / `StructuralMember` / `Health` へ注入する
  - スコープが破棄されたら `ChaosPhysicsServices` を空にする

### ChaosPhysicsSettings : ScriptableObject(`ChaosHotel.Physics`)
シーン全体の調整値(素材ごとの値は `FractureMaterialProfile`、部品ごとの値は各コンポーネント)。Assets > Create > Chaos Hotel > Physics Settings で作る。
- [Inspector] `maxBreaksPerFrame`(20。1フレームに割り始める件数)、`startBudgetMs`(2。割り始めに使う時間)、`stepBudgetMs`(2。割れる途中の物を進める時間)
- [Inspector] `maxDebris`(500。残せる破片の数)、`localSliceScale`(3。欠ける時に切り直す範囲 = 欠ける半径の何倍か。0 なら全体)
- [Inspector] `minFallDelay` / `maxFallDelay`(0.15 / 0.45。支えを失ってから落ちるまでのきしみの秒数)
- `static Default`: アセットを渡さなかった時の既定値(実行中に1つ作る)

### ChaosPhysicsServices(static、`ChaosHotel.Physics`)
サービスの static な参照。`[Inject]` が届かない物(実行中に Instantiate した物、起動時に非アクティブだった物)が拾う。
- `Fracture`(FractureService)、`Structure`(StructureService)、`Health`(HealthService)。スコープが無い時は null
- `IsAvailable`: サービスがセットされているか
- Play の開始時(`SubsystemRegistration`)に空にする

---

## 体力(Runtime/Health/、名前空間 ChaosHotel.Physics.Damage)

### struct DamageInfo
| フィールド | 型 | 意味 |
|---|---|---|
| amount | float | 減らす体力(J) |
| point | Vector3 | ダメージを受けた位置(割れ始めの点に使う) |
| source | GameObject | ぶつかってきた物(null 可) |
| impulse | Vector3 | 元になった衝突の力積(N·s)。ダメージを受けた物が押される向き。衝突以外は zero |
| energy | float | 元になった衝突の吸収エネルギー(J)。衝突以外は 0 |
| overkill | float | 体力を 0 にした時の余り(J)。`ApplyDamage` がイベントを出す前に入れる |

### Health : MonoBehaviour  `[DisallowMultipleComponent]`
物・客・プレイヤー共通の体力。
- [Inspector] `maxHealth`(3 J。Breakable の autoHealth なら上書き)、`regenPerSecond`(0.2 J/s)、`regenDelay`(5秒)
- プロパティ: `Current`、`Ratio`、`IsDead`、`LastDamageTime`、`Service`(HealthService)
- イベント: `Damaged(Health, DamageInfo)`、`Died(Health, DamageInfo)`、static `AnyDamaged(Health, DamageInfo)`(どの Health でも。Play の開始時に購読を空にする)
- `[Inject] Construct(HealthService)`。渡されていなければ Start で `ChaosPhysicsServices.Health` から拾う
- `ApplyDamage(DamageInfo)`: 体力を減らす。0 になったら `Died` を出す
- `Heal(float)`: 回復する(死んでいたら何もしない)
- `ResetToFull()`: 全回復して生き返らせる(maxHealth を変えた後や、日の切り替わりに)

### ImpactDamage : MonoBehaviour  `[RequireComponent(Health)]`
衝突で吸収したエネルギー E = J²/(2μ) を体力のダメージに変える。`OnCollisionEnter` だけで判定し、足し算して HealthService に積む(Tick でまとめて1回)。
- [Inspector] `damageThreshold`(0.5 J)、`damageScale`(1)、`instantKillEnergy`(0 = 無効。旧 `instantKillImpulse` の値を引き継ぐ)、`spawnGraceTime`(1秒)
- `internal ResolvePending()`: たまった衝突を1回のダメージにする(HealthService が呼ぶ)

### HealthService  [Service]
衝突ダメージの後計算と自然回復。Tick で、このフレームにぶつかった ImpactDamage を1回ずつ解決してから、体力が減っている Health だけを回復させる。
- `Track(Health)` / `Untrack(Health)`: Health が自分で呼ぶ
- `internal QueueImpact(ImpactDamage)`: ImpactDamage がそのフレーム最初の衝突で呼ぶ
- `RegeneratingCount`

---

## 破壊(Runtime/Fracture/、名前空間 ChaosHotel.Physics.Fracture)

### Breakable : MonoBehaviour  `[RequireComponent(Health, ImpactDamage)]`
体力が 0 になったら破片に分解する。
- [Inspector]
  - `fragmentMaterial`(Wood / Glass / Stone)、`profile`(null なら素材の既定値)
  - `fragmentCount`(6。一番強く割れた時の数)、`maxSplitDepth`(2)、`minSplitSize`(0.5)、`minFragmentVolume`(0.001)
  - `autoHealth`(true)、`strengthMultiplier`(1)、`allowChipping`(true)
  - `isFragment`(ガラスの破片用。割れると消えるだけ)
  - `splitDepth`(非表示)
- プロパティ: `IsBroken`、`Profile`、`Health`、`BreakEnergy`(割れるのに必要なエネルギー = 最大体力)
- `static ComputeBreakEnergy(FractureMaterialProfile, float volume, float multiplier = 1)`: `toughness × volume^(2/3) × multiplier`
- `[Inject] Construct(FractureService, HealthService)`。FractureService が渡されていなければ、Start と割れる時に `ChaosPhysicsServices.Fracture` から拾う
- `ForceBreak(Vector3 worldPoint, float excessEnergy = -1, Vector3 impulse = default)`: 体力に関係なく割る(FractureService の順番待ちに入る)。余りを渡すと破片の数と弾く速さに使う。省略なら `fragmentCount` で弾かない。`impulse`(この物が押される向きの力積)を渡すと、止まっている物なら衝突点の近くの破片をその向きに押し出す
- イベント(購読者の例外は Console に出すだけで、割れる処理は止めない):
  - `Broken`(`Action<Breakable, BreakInfo>`): 割れた・欠けた時。破片と残った塊を生成した直後、元の物体が消える直前。すでに破片のもの(`isFragment`)が消える時も呼ぶ(リストは空)
  - `static AnyBroken`: どの Breakable でも呼ばれる。Play の開始時に空にする
- `internal BeginBreak()`: FractureService から呼ばれ、割れる処理を始める
- `internal StepBreak()` → `StepResult`(`Waiting` / `Progressed` / `Finished`): 割れる処理を1段階進める(計算中 → 下ごしらえ → 入れ替え)。FractureService が時間の予算内で呼ぶ。サービスが無いシーンでは自分のコルーチンが毎フレーム呼ぶ
- `internal hasSolidFrame` / `localToSolid`: 立体テクスチャの座標の基準(破片には親が設定する)
- `internal convexCells` / `knownVolume`: 割れてできた物の形(凸の塊の集まり)と体積(破片・残った塊には親が設定する)。あれば次に割る時に見た目のメッシュの代わりに使う
- Health / ImpactDamage は RequireComponent で必ず付いている前提で、GetComponent で取るだけ(`AddComponent<Breakable>()` の直後でも取れる)

### struct BreakInfo
`Breakable.Broken` で渡す情報。座標は破片を生成した時点のワールド座標。
- `impactPoint`、`impulse`(割った衝突の力積。不明なら 0)、`excessEnergy`(余ったエネルギー J)、`volume`(割れる前の体積)、`profile`(素材)
- `fragments`(外れて飛んだ破片)、`remains`(欠ける壊れ方で残った塊。全体が砕けた時は空)、`Chipped`(remains があるか)

### FractureService  [Service]
- `[Inject] FractureService(ChaosPhysicsSettings)`(引数なしなら既定値)。予算と破片の上限は設定から読む
- `MaxDebris`(設定の `maxDebris`)、`DebrisCount` / `QueuedCount` / `InFlightCount`
- `internal Settings`
- `internal Request(Breakable)`: 破壊の順番待ちに積む
- `internal TrackInFlight(Breakable)`: 割れる途中の物として登録する(BeginBreak が呼ぶ)
- `QueuedCount`、`InFlightCount`
- `RegisterDebris(FragmentResources)` / `UnregisterDebris(FragmentResources)`: 破片数の上限の管理。超えたら古い順に Destroy する
- `DebrisCount`

### FractureMaterialProfile : ScriptableObject
メニュー Create > Chaos Hotel > Fracture Material Profile。
- `enum BreakPattern { Voronoi, GlassPanel }`
- [Inspector] `pattern`、`toughness`(J/m²)、`kineticEfficiency`(0〜1)、`momentumTransfer`(0〜1)、`blastRadius`、`maxFragmentSpeed`、`drag`、`grainStretch`、`jitter`、`density`、`fallbackColor`、`transparent`、`interiorMaterial`(切り口のマテリアル。空なら外側と同じ)
- `static GetDefault(Breakable.FragmentMaterial)`: コード内で作る既定値(木 / 石 / ガラス)。Play の開始時に作り直す
- `ToSettings()` → `FractureSettings`(1回の破壊で使う値のコピー)

### struct FracturePart  **(internal)**
欠けて残った塊1個。`mesh`(表面 + 外から見える切り口。中心が原点)、`center`、`volume`、`colliders`(凸の塊ごとの当たり判定。中心基準・内側に縮めてある)、`convexCells`(次に割る時のための凸の塊)。

### struct FracturePiece  **(internal)**
計算済みの破片1個。`mesh`(中心を原点にしたローカル座標。ボロノイはサブメッシュ0 = 表面、1 = 切り口)、`center`(ワールド)、`volume`、`cell`(ボロノイのセル番号。他は -1)、`neighbors`(切り口を共有する隣のセル。他は null)、`convexCells`(ボロノイの破片の形を凸の塊の集まりとして覚えたもの。他は null)、`colliders`(凸の塊ごとの当たり判定。null なら見た目のメッシュから1つ作る)。

### class ConvexCell(ConvexCell.cs)  **(internal)**
割れてできた物の形を作る凸の塊1つ。`triangles`(`FractureVertex[]`。持ち主のローカル座標、3頂点で1枚。`face` に面の札)、`volume`。仕組みは [physics/02 §5](physics/02_voronoi_fracture.md)。

### ConvexBodyBuilder(internal static、ConvexCell.cs)
切れ端(`Slice`: 三角形 + 1枚ごとの向こうの切れ端の番号)を1つの物にまとめる。
- 専用スレッドで動くので Mesh は作らない。`Body.mesh` は `FractureMeshUtility.MeshArrays`、`Body.colliders` は当たり判定の頂点の配列(`Vector3[][]`)
- `Build(List<Slice>, Matrix4x4 worldToSolid)` → `Body`(`mesh` / `center` / `volume` / `cells` / `colliders`)。残る塊用。合わせても凸のままの隣り合う切れ端は1つにまとめ、内側の面は描かない。平らな面の細い三角形は張り直す
- `BuildPieces(List<Slice>, Matrix4x4 worldToSolid)` → `List<Body>`: 外れた破片用。見えている面だけを1つの形にし(`cells` は1個、`colliders` は null)、離れた部分は別の Body にする
- `MeasureConvex(triangles, out volume, out centroid)`: 凸の塊の体積と重心

### VoronoiFracture(static)  **(internal)**
- `GenerateSeeds(Vector3 impact, Bounds, int count)`: 衝突点の周りに偏らせた種
- `GenerateChipSeeds(Vector3 impact, Bounds, int count, float chipRadius)`: 欠ける範囲(半径 1.5 × chipRadius の球)の中に一様に置いた種
- `GetGrainAxis(Transform, Mesh)`: 一番長い辺の向き(木目)
- `BuildCellPlanes(seeds, cellIndex, bounds, grainAxis, grainStretch, List<float4> planes, List<int> owners)`: セルを作る平面(外形6面 + 垂直二等分面。木目方向に伸ばす変換込み)。`owners` はその平面がどの種との二等分面か(外形は -1)

### VoronoiFractureTask : IDisposable  **(internal)**
ボロノイ1回分のジョブの発行と回収。
- `Schedule(worldVertices, triangleIndices, seeds, bounds, grainAxis, grainStretch)`: メッシュ全体を1つの塊として、セルごとに1ジョブ
- `Schedule(List<NativeArray<FractureVertex>> sourceTriangles, seeds, bounds, grainAxis, grainStretch, Vector3 sliceCenter = default, float sliceRadius = 0)`: 凸の塊(ワールド座標)ごとに切る。「セル × 凸の塊」ごとに1ジョブ。渡した配列はタスクが Dispose する。`sliceRadius > 0` なら、外接球がその球に掛からない凸の塊は切らずにそのまま通す(欠ける時用。→ physics/02 §5)
- `IsCompleted`
- `BeginAssembly(totalVolume, minFragmentVolume, Matrix4x4 worldToSolid, ChipRequest? chip)`(メイン): ジョブの完了を待ち、結果を配列に写してネイティブメモリを解放する(`worldToSolid` は立体テクスチャの座標の基準。`chip` を渡すと欠ける壊れ方)
- `Assemble()`(どのスレッドでも可。普通は `FractureWorker`): 島に分け、何を作るかを決めて、全部の形と頂点の配列を作る
- `FinishAssembly()`(メイン): 配列から Mesh を作り、`Pieces` / `Parts` に入れる
- `Pieces` / `Parts`: 作り終えた破片(`List<FracturePiece>`)と残る塊(`List<FracturePart>`)
- `Complete(totalVolume, minFragmentVolume, worldToSolid)` → `List<FracturePiece>` / `Complete(..., ChipRequest? chip, out List<FracturePart> parts)`: 上をその場で済ませる

### FractureWorker(static)  **(internal)**
割れる処理の組み立てを受け持つ専用のスレッド(1本。頼まれた順に1件ずつ)。ここで動く処理は Unity のオブジェクトに触らない。
- `Run(Action)` → `Work`: 仕事を頼む(スレッドが無ければ作る)
- `Work.IsDone` / `Error`(例外が出たらここに入る)/ `Cancel()`(まだ始まっていなければ処理しない)
- アプリの終了・ドメインのリロードで止まる
- Profiler にスレッド「ChaosHotel > FractureWorker」として登録してある
- `struct ChipRequest { impactPoint, radius }`
- `Dispose()`: ネイティブメモリを解放する(途中で物体が消えた時も)

### FractureCellJob : IJob  `[BurstCompile]` / struct FractureVertex  **(internal)**
1セルの切り出し。入力は `triangles` / `cellPlanes` / `planeOwners` / `meshCenter` / `meshExtent`、出力は `outVertices`(表面)/ `outCapVertices`(切り口)/ `outNeighbors`(隣のセル)/ `outCapOwners`(切り口1枚ごとの (向こうのセル, 頂点数))。三角形は3頂点で1つ。`FractureVertex` は position / normal / uv / edge(縁からの近さ)/ face(面の札。`SurfaceFace = -1` 表面、`CutFace = -2` 見えている切り口、0 以上 = その番号の凸の塊に接している内側の面)。

### GlassFracture(static)  **(internal)**
`Build(Vector3 impact, Bounds, int siteCount)` → `List<FracturePiece>`

### ChunkFracture(static)  **(internal)**
`Build(Vector3 impact, Bounds, int count, float jitter)` → `List<FracturePiece>`(メッシュが無い物用)

### FractureMeshUtility(static)  **(internal)**
- `SolidUVChannel = 3`: 立体テクスチャの座標(xyz、元の物体のローカル軸・m)と縁からの近さ(w)を入れる UV チャンネル
- `GetWorldVertices`、`BuildTriangleArray`、`BuildMesh(surface, caps, worldToSolid, out center)` / `BuildMesh(List surface, List caps, center, worldToSolid)`(サブメッシュ2つ)、`BuildMeshArrays(...)` → `MeshArrays`(配列だけ。どのスレッドでも可)と `CreateMesh(MeshArrays)` / `CreateColliderMesh(Vector3[])`(メインスレッド)、`WriteSolidCoords(mesh, localToSolid)`(ジョブを通らないメッシュ用)、`BuildInsetColliderMesh`(当たり判定用に2mm内側へ縮める)、`GeneratePlanarUVs`、`BuildConvexHullMesh`

### ColliderBaker(static)  **(internal)**
破片の当たり判定の cook(`Physics.BakeMesh`)をジョブで並列に済ませる。
- `Options`: cook の設定。MeshCollider にも同じ値を設定しないと再計算になる
- `Schedule(IReadOnlyList<Mesh>, out NativeArray<EntityId> ids)` → `JobHandle`(完了後に ids を Dispose する)

### FragmentFactory(static)  **(internal)**
- `struct Spawn`: settings / material(SharedMaterial)/ interiorMaterial / mesh / colliderMeshes(cook 済み。凸の塊ごとに1つ)/ position / rotation / volume / mass / velocity / angularVelocity / kick(割れた時に弾かれる速度)
- `FragmentMass(density, volume)`: 密度 × 体積(下限 0.05)
- `EnergyKick(settings, impactPoint, excessEnergy, centers, masses, kicks)`: 余ったエネルギーの `kineticEfficiency` 倍を、衝突点に近い破片ほど多く配って速度にする
- `MomentumKick(settings, impactPoint, impulse, centers, masses, kicks)`: 衝突の力積の `momentumTransfer` 倍を、同じ取り分で破片に配り、当たった向きの速度を kicks に足す(止まっていた物用)
- `CreateMaterial(FractureSettings, Material base)` → `SharedMaterial`(1回の破壊で1つ)
- `Create(Spawn)` → `GameObject`(MeshFilter / Renderer / 凸 MeshCollider(複数のことがある)/ Rigidbody / Grabbable / FragmentResources)

### FractureShaders(static)
- `DefaultLit`: コードでマテリアルを作る時のシェーダー。URP/Lit → Standard → Sprites/Default → UI/Default → Unlit/Color の順に探し、どれも無ければエラー表示用(ピンク)。破片の代わりの色・サンプルの建物・TestShooter の弾で使う

### FragmentResources : MonoBehaviour / class SharedMaterial(SharedMaterial は **internal**)
破片が消える時に、メッシュ2つを破棄し、マテリアルの参照を返す。
- `FragmentResources.Init(visual, collider, SharedMaterial)` / `Init(visual, Mesh[] colliders, SharedMaterial)`(欠けて残った塊は当たり判定が複数)
- `FragmentResources.TrackAsDebris(FractureService)`
- `SharedMaterial`: `Material`、`Retain()`、`Release()`(参照が0になったら Destroy)

---

## 建物の構造(Runtime/Structure/、名前空間 ChaosHotel.Physics.Structure)

### StructuralMember : MonoBehaviour  `[DisallowMultipleComponent]`
- `enum CollapseScale { Small, Large }`
- [Inspector] `isAnchor`、`collapse`(Small)、`pullable`(true)、`showGizmo`(true)
- プロパティ: `WorldBounds`、`IsDetached`、`IsFalling`(きしみ中)
- `[Inject] Construct(StructureService)`。渡されていなければ Start で `ChaosPhysicsServices.Structure` から拾う(それでも無ければ警告)
- `Detach()`: 構造から外して物理で落とす(Grabber が掴んだ時にも呼ぶ)
- イベント: `SupportLost`(支えを失ってきしみ始めた)、`Detached`(構造から外れて落ち始めた)、`static AnySupportLost` / `AnyDetached`(どの部材でも。Play の開始時に空にする)
- `internal NotifySupportLost()`: StructureService が呼ぶ
- `internal PrepareAsReplacement(StructureService)`: 欠けて残った塊として、Start を待たずに登録できる状態にする(外形は見た目から)
- `internal Service`: 使っている StructureService
- `static ComputeBounds(GameObject)`: トリガー以外のコライダー全体の AABB
- Awake で Rigidbody を Kinematic にする(無ければ 密度 × 体積 の質量で追加する)

### StructureGraph  **(internal)**
ゲーム中とエディタで共通のグラフ。
- 定数: `ContactTolerance = 0.03`、`MaxLateralHops = 2`
- `Node`
  - member / bounds / touchesGround / collapseOnAnyLoss / edges
  - bearingMode / originalSupports / lateralHops / supportLost
  - group / presetBearingMode / presetOriginalSupports(欠けて残った塊が元の部材から引き継ぐ値。同じ group 同士は辺を張らない)
  - `IsAnchor` / `IsSupported` / `ShouldFall`
- `Edge`: a / b / bearing / upper / contactCenter / `Other(node)`
- `Add(member, bounds)`、`Remove(node)`、`Clear()`、`Solve()`
- `Discover(node)` / `Discover(node, LayerMask)`: OverlapBox で辺を張る。LayerMask を省くと全レイヤー(StructureService と StructurePreview はこちら)

### StructureService  [Service]
- `static DebugLog`(false。true で落ちた理由を Console に出す。Play の開始時に false に戻す)
- `event SupportLost`(`Action<IReadOnlyList<StructuralMember>>`): 1回の計算で支えを失った部材をまとめて知らせる(連鎖の規模。リストは使い回すので、取っておくならコピー)
- `internal Nodes`、`internal Register(StructuralMember)`、`internal Unregister(StructuralMember)`
- `internal Replace(StructuralMember original, IReadOnlyList<StructuralMember> parts)`: 欠けて残った塊で元の部材を置き換える(支えの種類・最初の支えの数を引き継ぐ)

### StructureGizmos(static)  **(internal)**
`NodeColor(node)`、`DrawNode(node, falling)`、色の定数(Anchor / Supported / SupportedLarge / Hanging / Unsupported / BearingLine / LateralLine)

### StructurePreview(Editor/、名前空間 ChaosHotel.Physics.Editor、static、`[InitializeOnLoad]`)
メニュー Chaos Hotel > 構造のつながりを表示。変更のたびに StructureGraph を作り直して Scene ビューに描く。

### HotelBlockBuilder / StructureTestBuilder : MonoBehaviour(Samples/、名前空間 ChaosHotel.Physics.Samples)
サンプルの建物を生成する(コンテキストメニュー「ホテル棟を生成」/「テスト用の建物を生成」)。寸法・体力のしきい値は Inspector で設定する。

---

## 掴む(Runtime/Grab/、名前空間 ChaosHotel.Physics.Grab)

### Grabber : MonoBehaviour  `[DisallowMultipleComponent]`
Main Camera に1つだけ付ける(Camera が無い GameObject では警告を出して無効になる)。
- `static DefaultInput`(`System.Type`): 入力のコンポーネントが付いていない時に Awake で自動で付ける型。Input System があれば `GrabberMouseInput` が起動時に自分を登録する。null なら何も付けない
- [Inspector]
  - `grabDistance`(4)、`holdDistance`(1.5)
  - `positionSpring`(60 /s²)、`dampingRatio`(1)、`maxGrabForce`(300N)
  - `heldAngularDamping`(2)、`breakDistance`(2.5)、`maxGrabMass`(20)
  - `grabMask`(全レイヤー): 掴む対象を探すレイが当たるレイヤー
- `IsAimingAtGrabbable`(Crosshair が読む)、`IsHolding`
- 入力は読まない。入力のコンポーネントが呼ぶ:
  - `UpdateAim()`: 毎フレーム、掴む・放すより先に呼ぶ。掴んでいた物が消えていれば後片付けし、`IsAimingAtGrabbable` を更新する
  - `bool TryGrab()`: 正面の掴める物を掴む。既に掴んでいる時・無効な時は何もしない(false)
  - `Release()`: 手を離す
- Awake で `GrabberMouseInput` が無ければ自動で付ける(入力を分ける前のシーンもそのまま動くように)

### GrabberMouseInput : MonoBehaviour  `[RequireComponent(Grabber)]` `[DisallowMultipleComponent]`
asmdef `ChaosHotel.Physics.InputSystem`(`Runtime/Grab/InputSystem/`。Input System が入っている時だけ読み込まれる)。
Grabber のマウス入力。左クリックを押したら `TryGrab()`、離したら `Release()`。Grabber が無効な時・マウスが無い時は何もしない。別の入力を使う時は、これを無効にしておく(無効でも付いていれば自動では足されない)

### Grabbable : MonoBehaviour  `[RequireComponent(Rigidbody)]`
掴める物の目印と物理の安全弁。[Inspector] `maxSpeed`(10)、`maxDepenetrationSpeed`(2)。Awake で solverIterations 12/4、sleepThreshold 0.01 に設定する。

## プレイヤー・操作(ゲーム側、Assets/script/)

### PlayerController : MonoBehaviour  `[RequireComponent(Rigidbody)]`
[Inspector] `moveSpeed`(4)、`lookSpeed`(0.1)、`mass`(15)、`acceleration`(15)、`flyMode`(true)、`verticalSpeed`(4)

### CameraLook : MonoBehaviour
上下の視点。[Inspector] `lookSpeed`

### Crosshair : MonoBehaviour
画面中央の点。掴める物を狙うと色が変わる。[Inspector] `grabber`、`normalColor`、`aimColor`、`size`

### TestShooter : MonoBehaviour
検証用。右クリックで弾、ホイールで速さ、数字キー 1〜4 で視線の先に段階別の爆弾、画面左下に速さ・運動量・エネルギー・最後の爆弾を表示する。弾のマテリアルは `FractureShaders.DefaultLit`。
- 爆弾: 半径の中の `Health` に、一番近い点でのエネルギー `E × (1 − 距離/半径)²` をダメージとして与える(力積は爆心から外向き、大きさは弾と同じ質量で当たった時の目安)。半径の中の動いている物は、その `bombKineticShare` 倍を運動エネルギーとして外向きに飛ばす
[Inspector] `bulletSpeed`(25)、`minSpeed`(2)、`maxSpeed`(80)、`speedStepRatio`(1.15)、`bulletMass`(2)、`bulletSize`、`bulletLifetime`、`bulletColor`、`bombLevels`(500J・2m / 2000J・3m / 8000J・4m / 30000J・6m)、`bombFallbackDistance`(10)、`bombKineticShare`(0.1)、`bombMaxSpeed`(20)
