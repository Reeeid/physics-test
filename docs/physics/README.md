# Chaos Hotel 物理システム概要

ホテル全体を「掴める・壊せる・崩れる」ようにするための物理まわりの構成と仕組みをまとめたドキュメントです。
全体の仕様は [../spec.md](../spec.md)、クラスごとの API は [../api_reference.md](../api_reference.md)。

| ドキュメント | 内容 |
|---|---|
| [01_grab_and_impact.md](01_grab_and_impact.md) | 掴む(バネ-ダンパー)/ 壊れる判定(衝突エネルギーと体力)/ 暴発を防ぐ物理設定 |
| [02_voronoi_fracture.md](02_voronoi_fracture.md) | 3Dボロノイで元メッシュを切り出す仕組み(Burstジョブ、切り口の生成、木目) |
| [03_fragments.md](03_fragments.md) | 破片の生成と入れ替え、当たり判定、再分割、ガラス、処理件数の制限 |
| [04_structure_graph.md](04_structure_graph.md) | 建物の構造グラフ(支えのつながりで、柱を抜くとその一角が連鎖して崩れる) |
| [05_tuning.md](05_tuning.md) | 調整できる数値の一覧、性能の考え方、今後の課題 |

## 全体の構成

```
                         ┌───────────────────────────── VContainer ─────────────────────────────┐
                         │ GameLifetimeScope → builder.RegisterChaosPhysics()                   │
                         │   ├─ FractureService  (ITickable) 破壊の順番待ちと、時間の予算内の段階処理 │
                         │   ├─ StructureService (ITickable) 支えのグラフ                       │
                         │   └─ HealthService    (ITickable) 衝突ダメージの後計算と自然回復     │
                         └──────────┬──────────────────────────────┬───────────────────────────┘
                                    │ Inject                       │ Inject
  ┌──────────────┐  体力が0　  ┌──▼────────┐  Request      ┌──────▼──────────┐
  │ 衝突 / 弾    ├─────────────►│ Breakable ├──────────────►│ FractureService │
  └──────────────┘              └──▲──┬─────┘◄─BeginBreak/Step─┴────────────────┘
                                   │  │
            Health.Died(体力0)│  │ 割れ方の計算
  ┌──────────────────┐             │  ├─ VoronoiFracture + FractureCellJob (Burst, 木・石)
  │ StructuralMember ├─────────────┘  ├─ GlassFracture  (2Dボロノイ+押し出し)
  │  (柱・梁・床)     │                 ├─ ChunkFracture  (メッシュが無い物の予備)
  └───────┬──────────┘                 └─ FragmentFactory(GameObject・マテリアル・コライダー・Rigidbody)
          │ Register / Unregister / Detach
          ▼
   StructureService ── 支えを失った → Detach(物理で落下)── 地面に激突 → Breakable が割れる → 連鎖
```

Inject は起動時にシーンにある物だけに届く。実行中に Instantiate した物などは、Start で `ChaosPhysicsServices`(コンテナを作った時に同じサービスを置く static な参照)から拾う。

## ファイル構成

物理まわりは UPM の埋め込みパッケージ `Packages/com.chaoshotel.physics/` にある(導入手順はその README.md)。

```
Packages/com.chaoshotel.physics/
  package.json / README.md
  Runtime/                       asmdef ChaosHotel.Physics
    ChaosPhysicsContainerBuilderExtensions.cs  builder.RegisterChaosPhysics(): サービスの登録とシーン内コンポーネントへの注入
    ChaosPhysicsServices.cs      サービスの static な参照(注入が届かない、実行中に生まれた物が拾う)
    Fracture/                    名前空間 ChaosHotel.Physics.Fracture
      Breakable.cs               いつ割れるか、元の物体と破片の入れ替え(MonoBehaviourは薄く保つ)
      FractureService.cs         破壊の順番待ち(1フレーム20件まで始める)と、割れる途中の物を時間の予算内で進める
      ColliderBaker.cs           破片の当たり判定の cook をジョブで並列に済ませる(Physics.BakeMesh)
      FractureMaterialProfile.cs 素材ごとの設定(ScriptableObject)+ FractureSettings / FracturePiece
      VoronoiFracture.cs         種と切断平面の生成、ジョブの発行と回収(VoronoiFractureTask)
      FractureCellJob.cs         1セル分の切り出し(Burst)
      GlassFracture.cs           ガラスの割れ方
      ChunkFracture.cs           予備の割れ方
      FractureMeshUtility.cs     メッシュ変換・内側に縮めたコライダー・凸包
      FragmentFactory.cs         破片のGameObjectを組み立てる
      FragmentResources.cs       破片のメッシュ・マテリアルの破棄
      FractureShaders.cs         コードで作るマテリアルのシェーダー(URP が無い時の代わりも探す)
    Health/                      名前空間 ChaosHotel.Physics.Damage(Health クラスとの衝突を避けた名前)
      Health.cs / ImpactDamage.cs / HealthService.cs   体力・衝撃ダメージ・自然回復(物・客・プレイヤー共通)
    Structure/                   名前空間 ChaosHotel.Physics.Structure
      StructuralMember.cs        建物の部材(グラフの頂点)+ StructureGizmos(描画)
      StructureGraph.cs          支えのグラフと判定(ゲーム中とエディタで共通)
      StructureService.cs        ゲーム中の管理(登録・たどり直し・きしんでから落とす)
    Grab/                        名前空間 ChaosHotel.Physics.Grab
      Grabber.cs                 掴む(入力は読まない。UpdateAim / TryGrab / Release を公開)
      GrabberMouseInput.cs       Grabber のマウス入力(左クリックで掴む・離す)
      Grabbable.cs               掴める物のマーカーと物理の安全弁
  Editor/                        asmdef ChaosHotel.Physics.Editor
    StructurePreview.cs          エディタでのつながり表示
  Samples/                       asmdef ChaosHotel.Physics.Samples
    HotelBlockBuilder.cs         柱と梁の3階建てのサンプルを生成する
    StructureTestBuilder.cs      試験用の2階建てを生成する

Assets/script/                   asmdef ChaosHotel.Game(ゲーム側)
  GameLifetimeScope.cs           builder.RegisterChaosPhysics() を呼ぶだけ
  PlayerController.cs / CameraLook.cs / Crosshair.cs / TestShooter.cs / PlayerProjectile.cs
```

## 設計の方針

- **MonoBehaviourは「Unityとの接点」だけ**。衝突の受け取り、Inspectorの値、Destroy。計算は static クラスや純粋な C# クラスに分け、単体で読める・差し替えられるようにする。
- **重い計算はワーカースレッドへ**。ボロノイの切り出しはセルごとに独立しているので、Burstジョブで並列化する。当たり判定の cook もジョブで済ませる。メインスレッドはMeshの作成と入れ替えだけ。
- **フレームごとの予算**。破壊は FractureService のキューに積み、始めるのは1フレーム20件まで、メッシュ作成と入れ替えは1フレーム2msまで。構造の再計算はグラフが変わったフレームだけ1回。連鎖崩壊でも固まらない。
- **見た目の一貫性を優先**。破片は元メッシュをそのまま切った形で、組み合わせると元に戻る。元のUV・法線を引き継ぎ、切り口だけ新しく作る。
- **エネルギーの収支**。体力は J。割れるのに必要なエネルギーは素材の靭性と大きさで決まり、使い切れずに余ったエネルギーで破片の数と飛ぶ速さが決まる。
- **「違和感のない」崩れ方**。衝突点の近くだけ弾け、離れた塊はほぼ力を受けずに重力で崩れる。破片の当たり判定は2mm内側に縮めて、生成した瞬間の押し合い(爆発)を防ぐ。
