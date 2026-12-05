# Changelog

このパッケージの変更点。書き方は [Keep a Changelog](https://keepachangelog.com/ja/1.1.0/) に、版の付け方は [Semantic Versioning](https://semver.org/lang/ja/) に従う。
0.x の間は、公開している API も変わることがある。

## [0.1.0] - 未リリース

最初の版。

### 追加
- 破壊: 体力が 0 になった物を3Dボロノイ(Burst ジョブ)で切り分ける。ガラスは2Dボロノイ。欠ける壊れ方(穴が開く・折れる)と、欠けて残った塊の再分割
- 体力: 衝突のエネルギーによるダメージ、自然回復
- 建物の構造: 支えのグラフ、連鎖崩壊
- 掴む: バネ-ダンパーで持つ `Grabber`、Input System 用の `GrabberMouseInput`(別アセンブリ。Input System が無ければ読み込まれない)
- イベント: `Breakable.Broken` / `AnyBroken`(`BreakInfo`)、`StructuralMember.SupportLost` / `Detached`、`StructureService.SupportLost`
- 全体の調整値 `ChaosPhysicsSettings`(`RegisterChaosPhysics(settings)` で渡す)
- EditMode テスト(繰り返し欠けさせても形が閉じたまま・体積が増えない、など)

### 性能
- 組み立て(島分け・凸の塊のまとめ直し・頂点の配列作り)を専用スレッドで行う
- 欠ける時は、当たった所の近くの凸の塊だけを切り直す
