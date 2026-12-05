# 05. 調整できる数値・性能・今後の課題

## Breakable

| 項目 | 既定 | 意味 |
|---|---|---|
| fragmentMaterial | Wood | プロファイル未設定時の既定値を選ぶ |
| profile | なし | `FractureMaterialProfile` アセット(Create > Chaos Hotel > Fracture Material Profile) |
| fragmentCount | 6 | 1回の破壊での破片数(ボロノイの種の数) |
| maxSplitDepth | 2 | 元の物体から数えて何回まで割れるか |
| minSplitSize | 0.5 | 一番長い辺がこれ以上の破片だけ再分割できる |
| minFragmentVolume | 0.001 | これ未満の破片は生成しない(10cm角)。ガラスは対象外 |


## Health / ImpactDamage

| 項目 | 既定 | 意味 |
|---|---|---|
| maxHealth | 3 | 最大体力(J)。Breakable の autoHealth が有効なら上書きされる |
| regenPerSecond | 0.2 | 毎秒の自然回復量(J/s。0で回復しない) |
| regenDelay | 5 | 最後のダメージから回復が始まるまでの秒数 |
| damageThreshold | 0.5 | これ以下の吸収エネルギー(J)はノーダメージ |
| damageScale | 1 | しきい値を超えたエネルギー1Jあたりのダメージ |
| instantKillEnergy | 0 | これ以上の吸収エネルギー(J)なら一撃で0(0で無効) |
| spawnGraceTime | 1.0 | 生成直後に衝撃を無視する秒数(再分割できる破片は0.15、欠けて残った塊は0.3) |

## Breakable(丈夫さ)

| 項目 | 既定 | 意味 |
|---|---|---|
| autoHealth | true | 最大体力を、割れるのに必要なエネルギー `toughness × 体積^(2/3) × strengthMultiplier` にする |
| strengthMultiplier | 1 | この物だけ丈夫さを変える倍率 |
| fragmentCount | 6 | 一番強く割れた時の破片の数(ぎりぎりなら1/3、最低2) |

| allowChipping | true | 素材の chipping が有効な時に、この物も欠けるか |

サンプルの割れるエネルギーの目安: 木 30cm 箱 27J / 壁 1枚 280J、石 30cm 箱 72J / 梁 400J / 柱 765J / 床板 1100J、窓ガラス 3.6J。弾(2kg・25m/s)は 625J。

## FractureMaterialProfile の既定値

| | 木 | 石 | ガラス |
|---|---|---|---|
| 割れ方 | Voronoi | Voronoi | GlassPanel |
| toughness(J/m²) | 300 | 800 | 15 |
| kineticEfficiency | 0.15 | 0.05 | 0.3 |
| momentumTransfer | 0.5 | 0.5 | 0.5 |
| blastRadius | 0.5 | 0.1 | 0.8 |
| maxFragmentSpeed | 20 | 20 | 20 |
| chipping | true | true | false |
| chipRadiusScale | 0.5 | 0.5 | 0.5 |
| drag | 0.3 | 1 | 0.2 |
| grainStretch | 4 | 1 | 1 |
| density | 15 | 40 | 8 |

## StructuralMember

| 項目 | 既定 | 意味 |
|---|---|---|
| isAnchor | false | 基礎として固定(支えの起点になる) |
| collapse | Small | 小さく: 支えが全部消えたら落ちる / 大きく: 支えが1つでも消えたら落ちる |
| pullable | true | プレイヤーが掴んで引き抜けるか |
| showGizmo | true | Play中、Scene ビューに支えの状態を表示 |

コード内の定数: 接触とみなす隙間3cm(`StructureGraph.ContactTolerance`)、横付けの段数2(`MaxLateralHops`)、落ちるまでのきしみ0.15〜0.45秒は `ChaosPhysicsSettings.minFallDelay` / `maxFallDelay` で変えられる。

## Grabber

| 項目 | 既定 | 意味 |
|---|---|---|
| grabMask | 全レイヤー | 掴む対象を探すレイが当たるレイヤー |

(他の値は [01](01_grab_and_impact.md) と [api_reference](../api_reference.md) を参照)

## 破片

| 項目 | 既定 | 意味 |
|---|---|---|
| ChaosPhysicsSettings.maxBreaksPerFrame | 20 | 1フレームに始める破壊の数 |
| ChaosPhysicsSettings.startBudgetMs | 2 | 割り始める(ジョブの入力を用意して投げる)のに使ってよい、1フレームあたりの時間(ms) |
| ChaosPhysicsSettings.stepBudgetMs | 2 | 割れる途中の物(メッシュ作成・入れ替え)を進めるのに使ってよい、1フレームあたりの時間(ms) |
| ChaosPhysicsSettings.maxDebris | 500 | シーンに残せる破片の数。超えたら古い順に消す |
| ChaosPhysicsSettings.localSliceScale | 3 | 欠ける時に切り直す範囲(欠ける半径の何倍か)。0 なら毎回全体を切り直す |

破片が消える時は、その破片のメッシュ(見た目用・当たり判定用)も破棄する。マテリアルは1回の破壊で1つを全破片で共有し、使っている破片が全部消えたら破棄する(`FragmentResources`)。

## 性能の考え方

| 処理 | どこで | コスト |
|---|---|---|
| 衝撃の判定 | 物理コールバック(Enter のみ)+ HealthService | コールバックは足し算だけ。ダメージはぶつかった物だけ Tick で1回 |
| ボロノイの切り出し | Burstジョブ(並列) | 主な負荷。メインスレッドは待たない |
| Mesh作成・入れ替え | メインスレッド | 破片数 × 頂点数 |
| 割り始め | `Breakable.BeginBreak`(メインスレッド) | ジョブの入力の用意。重ならない「セル × 凸の塊」は投げない。1フレーム2msまで |
| 組み立て | `VoronoiFractureTask.Assemble`(専用スレッド `FractureWorker`)+ `FinishAssembly`(メイン、Mesh 作成のみ) | メインスレッドは結果を写すのと Mesh を作るだけ。爆弾10回で1フレーム最大 2ms。欠ける時は当たった所の近くの凸の塊だけ切り直す(→ [02 §5](02_voronoi_fracture.md)) |
| 凸の塊のまとめ直し | `ConvexBodyBuilder.Build`(専用スレッド) | 隣の組ごとに1回だけ判定。穴だらけの石の壁に25発撃って、1フレーム数ms(直す前は1回 7 秒かかった。→ [02 §5](02_voronoi_fracture.md)) |
| 凸コライダーの生成 | `ColliderBaker`(ジョブで並列に cook) | 入れ替えのフレームでは入れるだけ。破片39個で 4.8ms → 0.2ms(メインスレッド) |
| 破壊の件数 | FractureService | 始めるのは1フレーム最大20件。進めるのは1フレーム2msまで |
| 構造の再計算 | StructureService | グラフが変わったフレームだけ O(N) |
| 残っている破片 | FractureService | 500個まで。古い順に消し、メッシュ・マテリアルも破棄 |
| 立っている部材 | Kinematic | 物理エンジンの負荷ほぼ無し |

同じ条件で繰り返し測るには、`TestShooter` の爆弾(数字キー 1〜4: 500J・2m / 2000J・3m / 8000J・4m / 30000J・6m)を使う。
ホテルの同じ所に 8000J を10回落とした時(破片 約550個):

| | 対策前 | 対策後 |
|---|---|---|
| 一番重いフレーム | 37ms | 28ms(33ms超え 0) |
| 割り始め(1フレーム最大) | 20ms | 2.6ms |
| 組み立て(1フレーム最大、メインスレッド) | 26ms | 2.2ms(専用スレッドへ移した後) |
| 当たり判定の数 | 1633 | 約1100〜1270 |
| 破片の頂点の合計 | 32万 | 19〜23万 |

計測は Profiler の CPU Usage で「Scripts」と「Physics」を見る。Burst化の前後で Scripts のスパイクが大きく減ったことを確認済み。

重い所を見分けるための目印(ProfilerMarker)が付いている。Hierarchy に次の名前で出る:
`Chaos.Fracture.Step` / `Chaos.Fracture.Begin`(FractureService)、`Chaos.Breakable.ToWorld` / `Schedule`(割り始め)、`Chaos.Breakable.Complete`(組み立て)/ `StartBaking` / `Spawn`、`Chaos.Voronoi.Assemble` / `BuildBody`(専用スレッド。Profiler の Timeline で「ChaosHotel > FractureWorker」のスレッドに出る)、`Chaos.Convex.Merge` / `Output` / `Simplify`(凸の塊のまとめ直しと面の張り直し)、`Chaos.Structure.Discover` / `Solve`、`Chaos.Health.Tick`

## 今後の課題

- 破片のプール(生成・破棄のGC負荷を減らす)
- 破片の上限で消す時に、遠い・小さい物を優先する/縮みながら消す
- ガラスの元UVの引き継ぎ
- 構造グラフ: OBB判定、島ごとにまとめて落とす。欠けて細くなった部材ほど支えが弱くなる(今は外枠の箱で判定するので変わらない)
- 欠けた塊の木目: 塊はワールド軸で作るので、2回目以降の木目の向きは塊の外枠の一番長い辺から決め直している
- 1日の切り替わりで体力を全回復(`Health.ResetToFull()`)
- 「きしみ」の音とパーティクル(現在は震えるだけ)
