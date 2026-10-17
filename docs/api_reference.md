# API リファレンス

`Assets/script/` 以下のクラスの公開 API。名前空間は使っていない(すべてグローバル)。仕様は [spec.md](spec.md)、仕組みは [physics/](physics/README.md)。

凡例:
- **[Inspector]**: Inspector で設定する public フィールド(括弧内は既定値)
- **[Inject]**: VContainer が呼ぶ
- **[Service]**: VContainer に登録されたサービス(`ITickable`)

---

## 起動・DI

### GameLifetimeScope : LifetimeScope
シーンに1つ置く。`FractureService` / `StructureService` / `HealthService` を `RegisterEntryPoint().AsSelf()` で登録する。起動時に、シーン内の `Breakable` / `StructuralMember` / `Health` へ注入する。

---

## 体力(Assets/script/Health/)

### struct DamageInfo
| フィールド | 型 | 意味 |
|---|---|---|
| amount | float | 減らす体力 |
| point | Vector3 | ダメージを受けた位置(割れ始めの点に使う) |
| source | GameObject | ぶつかってきた物(null 可) |

### Health : MonoBehaviour  `[DisallowMultipleComponent]`
物・客・プレイヤー共通の体力。
- [Inspector] `maxHealth`(3)、`regenPerSecond`(0.2)、`regenDelay`(5秒)
- プロパティ: `Current`、`Ratio`、`IsDead`、`LastDamageTime`、`Service`(HealthService)
- イベント: `Damaged(Health, DamageInfo)`、`Died(Health, DamageInfo)`
- `[Inject] Construct(HealthService)`
- `ApplyDamage(DamageInfo)`: 体力を減らす。0 になったら `Died` を出す
- `Heal(float)`: 回復する(死んでいたら何もしない)
- `ResetToFull()`: 全回復して生き返らせる(maxHealth を変えた後や、日の切り替わりに)

### ImpactDamage : MonoBehaviour  `[RequireComponent(Health)]`
衝突の力積を体力のダメージに変える。`OnCollisionEnter` / `OnCollisionStay` で判定する(Stay では自分の重さの分を差し引く)。
- [Inspector] `damageThreshold`(1 N·s)、`damageScale`(1)、`instantKillImpulse`(0 = 無効)、`spawnGraceTime`(1秒)

### HealthService  [Service]
自然回復。体力が減っている Health だけを集合で持ち、毎フレーム回復させる。
- `Track(Health)` / `Untrack(Health)`: Health が自分で呼ぶ
- `RegeneratingCount`

---

## 破壊(Assets/script/Breakable.cs, Assets/script/Fracture/)

### Breakable : MonoBehaviour  `[RequireComponent(Health, ImpactDamage)]`
体力が 0 になったら破片に分解する。
- [Inspector]
  - `fragmentMaterial`(Wood / Glass / Stone)、`profile`(null なら素材の既定値)
  - `fragmentCount`(6)、`maxSplitDepth`(2)、`minSplitSize`(0.5)、`minFragmentVolume`(0.001)
  - `isFragment`(ガラスの破片用。割れると消えるだけ)
  - `splitDepth`(非表示)
- プロパティ: `IsBroken`、`Profile`、`Health`
- `[Inject] Construct(FractureService, HealthService)`
- `ForceBreak(Vector3 worldPoint)`: 体力に関係なく割る(FractureService の順番待ちに入る)
- `ExecuteBreak()`: FractureService から呼ばれ、実際に割る
- 古いシーンの `durability` は、最初の OnValidate で一度だけ Health / ImpactDamage に引き継ぐ

### FractureService  [Service]
- 定数: `MaxBreaksPerFrame = 20`、`MaxDebris = 500`
- `Request(Breakable)`: 破壊の順番待ちに積む
- `RegisterDebris(FragmentResources)` / `UnregisterDebris(FragmentResources)`: 破片数の上限の管理。超えたら古い順に Destroy する
- `DebrisCount`

### FractureMaterialProfile : ScriptableObject
メニュー Create > Chaos Hotel > Fracture Material Profile。
- `enum BreakPattern { Voronoi, GlassPanel }`
- [Inspector] `pattern`、`explosionForce`、`blastRadius`、`drag`、`grainStretch`、`jitter`、`density`、`fallbackColor`、`transparent`
- `static GetDefault(Breakable.FragmentMaterial)`: コード内で作る既定値(木 / 石 / ガラス)
- `ToSettings()` → `FractureSettings`(1回の破壊で使う値のコピー)

### struct FracturePiece
計算済みの破片1個。`mesh`(中心を原点にしたローカル座標)、`center`(ワールド)、`volume`。

### VoronoiFracture(static)
- `GenerateSeeds(Vector3 impact, Bounds, int count)`: 衝突点の周りに偏らせた種
- `GetGrainAxis(Transform, Mesh)`: 一番長い辺の向き(木目)
- `BuildCellPlanes(seeds, cellIndex, bounds, grainAxis, grainStretch, List<float4> planes)`: セルを作る平面(外形6面 + 垂直二等分面。木目方向に伸ばす変換込み)

### VoronoiFractureTask : IDisposable
ボロノイ1回分のジョブの発行と回収。
- `Schedule(worldVertices, triangleIndices, seeds, bounds, grainAxis, grainStretch)`
- `IsCompleted`
- `Complete(totalVolume, minFragmentVolume)` → `List<FracturePiece>`(小さすぎる破片のメッシュはここで破棄する)
- `Dispose()`: ネイティブメモリを解放する(途中で物体が消えた時も)

### FractureCellJob : IJob  `[BurstCompile]` / struct FractureVertex
1セルの切り出し。入力は `triangles` / `cellPlanes` / `meshCenter` / `meshExtent`、出力は `outVertices`(3頂点で1三角形)。`FractureVertex` は position / normal / uv。

### GlassFracture(static)
`Build(Vector3 impact, Bounds, int siteCount)` → `List<FracturePiece>`

### ChunkFracture(static)
`Build(Vector3 impact, Bounds, int count, float jitter)` → `List<FracturePiece>`(メッシュが無い物用)

### FractureMeshUtility(static)
`GetWorldVertices`、`BuildTriangleArray`、`BuildMesh`、`BuildInsetColliderMesh`(当たり判定用に2mm内側へ縮める)、`GeneratePlanarUVs`、`BuildConvexHullMesh`

### FragmentFactory(static)
- `struct Spawn`: settings / material(SharedMaterial)/ mesh / position / rotation / impactPoint / volume / velocity / angularVelocity
- `CreateMaterial(FractureSettings, Material base)` → `SharedMaterial`(1回の破壊で1つ)
- `Create(Spawn)` → `GameObject`(MeshFilter / Renderer / 凸 MeshCollider / Rigidbody / Grabbable / FragmentResources)

### FragmentResources : MonoBehaviour / class SharedMaterial
破片が消える時に、メッシュ2つを破棄し、マテリアルの参照を返す。
- `FragmentResources.Init(visual, collider, SharedMaterial)`
- `FragmentResources.TrackAsDebris(FractureService)`
- `SharedMaterial`: `Material`、`Retain()`、`Release()`(参照が0になったら Destroy)

---

## 建物の構造(Assets/script/Structure/)

### StructuralMember : MonoBehaviour  `[DisallowMultipleComponent]`
- `enum CollapseScale { Small, Large }`
- [Inspector] `isAnchor`、`collapse`(Small)、`pullable`(true)、`showGizmo`(true)
- プロパティ: `WorldBounds`、`IsDetached`、`IsFalling`(きしみ中)
- `[Inject] Construct(StructureService)`
- `Detach()`: 構造から外して物理で落とす(Grabber が掴んだ時にも呼ぶ)
- `static ComputeBounds(GameObject)`: トリガー以外のコライダー全体の AABB
- Awake で Rigidbody を Kinematic にする(無ければ 密度 × 体積 の質量で追加する)

### StructureGraph
ゲーム中とエディタで共通のグラフ。
- 定数: `ContactTolerance = 0.03`、`MaxLateralHops = 2`
- `Node`
  - member / bounds / touchesGround / collapseOnAnyLoss / edges
  - bearingMode / originalSupports / lateralHops / supportLost
  - `IsAnchor` / `IsSupported` / `ShouldFall`
- `Edge`: a / b / bearing / upper / contactCenter / `Other(node)`
- `Add(member, bounds)`、`Remove(node)`、`Clear()`、`Discover(node)`(OverlapBox で辺を張る)、`Solve()`

### StructureService  [Service]
- `static DebugLog`(false。true で落ちた理由を Console に出す)
- `Nodes`、`Register(StructuralMember)`、`Unregister(StructuralMember)`

### StructureGizmos(static)
`NodeColor(node)`、`DrawNode(node, falling)`、色の定数(Anchor / Supported / SupportedLarge / Hanging / Unsupported / BearingLine / LateralLine)

### StructurePreview(Editor、static、`[InitializeOnLoad]`)
メニュー Chaos Hotel > 構造のつながりを表示。変更のたびに StructureGraph を作り直して Scene ビューに描く。

### HotelBlockBuilder / StructureTestBuilder : MonoBehaviour
サンプルの建物を生成する(コンテキストメニュー「ホテル棟を生成」/「テスト用の建物を生成」)。寸法・体力のしきい値は Inspector で設定する。

---

## プレイヤー・操作

### PlayerController : MonoBehaviour  `[RequireComponent(Rigidbody)]`
[Inspector] `moveSpeed`(4)、`lookSpeed`(0.1)、`mass`(15)、`acceleration`(15)、`flyMode`(true)、`verticalSpeed`(4)

### CameraLook : MonoBehaviour
上下の視点。[Inspector] `lookSpeed`

### Grabber : MonoBehaviour  `[DisallowMultipleComponent]`
Main Camera に1つだけ付ける(Camera が無い GameObject では警告を出して無効になる)。
- [Inspector]
  - `grabDistance`(4)、`holdDistance`(1.5)
  - `positionSpring`(60 /s²)、`dampingRatio`(1)、`maxGrabForce`(300N)
  - `heldAngularDamping`(2)、`breakDistance`(2.5)、`maxGrabMass`(20)
- `IsAimingAtGrabbable`(Crosshair が読む)

### Grabbable : MonoBehaviour  `[RequireComponent(Rigidbody)]`
掴める物の目印と物理の安全弁。[Inspector] `maxSpeed`(10)、`maxDepenetrationSpeed`(2)。Awake で solverIterations 12/4、sleepThreshold 0.01 に設定する。

### Crosshair : MonoBehaviour
画面中央の点。掴める物を狙うと色が変わる。[Inspector] `grabber`、`normalColor`、`aimColor`、`size`

### TestShooter : MonoBehaviour
検証用。右クリックで弾、ホイールで速さ、画面左下に速さ・運動量・エネルギーを表示する。
[Inspector] `bulletSpeed`(25)、`minSpeed`(2)、`maxSpeed`(80)、`speedStepRatio`(1.15)、`bulletMass`(2)、`bulletSize`、`bulletLifetime`、`bulletColor`
