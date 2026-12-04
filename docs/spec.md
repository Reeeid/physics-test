# Chaos Hotel 仕様書(物理プロトタイプ)

CAPCOM GAMES COMPETITION 2027 向けの、物理カオスなホテルゲームのプロトタイプ。現在の範囲は「掴む・壊す・建物が崩れる」。
仕組みの詳細は [physics/](physics/README.md)、クラスごとの API は [api_reference.md](api_reference.md)。

- エンジン: Unity 6000.4.0f1 / URP 17.4 / 新 Input System
- 主なパッケージ: VContainer 1.19.0、Burst、Collections、Mathematics、com.unity.pipeline(Unity CLI からエディタを操作する用)
- 物理設定: 重力 -6、Default Max Depenetration Velocity 3

---

## 1. 操作(プレイヤー)

| 入力 | 動作 |
|---|---|
| WASD | 移動(4 m/s、加速度の上限つき) |
| マウス | 視点(左右は体ごと、上下はカメラだけ) |
| Space / Ctrl | 上昇 / 下降(飛行モード中) |
| F | 飛行モード ⇔ 歩行(重力あり)の切り替え。既定は飛行モード |
| 左クリック(押し続ける) | 掴む。離すと手放す |
| 右クリック | 検証用の弾を撃つ |
| マウスホイール | 弾の速さを変える(1目盛り1.15倍、2〜80 m/s) |
| Esc | カーソルのロック切り替え |

プレイヤーは質量15の Rigidbody。速度を直接上書きせず、加速度の上限つきで目標速度に近づける(物を押す力が無限にならない)。

## 2. 掴む(Grabber、Main Camera に1つだけ)

- 掴める物: `Grabbable` が付いた動く Rigidbody で、質量 20kg 以下。または引き抜ける建物の部材(`StructuralMember.pullable`。掴んだ瞬間に構造から外れる)。
- つまんだ点を、カメラ前方 1.5m の点へバネ-ダンパーで引き寄せる。回転は物理に任せる(つまんだ点からぶら下がって揺れる)。
- 暴れ対策:
  - 力 = 質量 ×(硬さ × ズレ − 減衰 × 速度)。減衰は臨界減衰(2√硬さ × 減衰比1)
  - 力の上限は 300N。重い物はゆっくり付いてくる
  - 掴んでいる間はプレイヤーの体と当たらない
  - 回転の減速を強める(離したら元に戻す)
- 2.5m 以上離れたら自動で手放す。掴めるのは同時に1個だけ。
- 入力は `GrabberMouseInput`(左クリックを押したら掴み、離したら手放す)に分けてある。Grabber は入力を読まず、`UpdateAim()` / `TryGrab()` / `Release()` を公開する。GrabberMouseInput が付いていなければ Grabber の Awake で自動で付く(入力を分ける前のシーンも、保存し直さずにそのまま動くように)。
- 掴む対象を探すレイは `grabMask`(既定は全レイヤー)。
- 未対応(課題): 重い物を引きずった時に、プレイヤー側が引っ張られる。

## 3. 体力とダメージ(物・客・プレイヤー共通)

- 部品は3つに分ける。
  - `Health`: 体力
  - `ImpactDamage`: 衝突で体力を減らす
  - `HealthService`: 時間で回復させる
- 0 になった時に何が起きるかは、別のコンポーネントが `Health.Died` を受けて決める。物なら割れる(Breakable)。
- 単位はエネルギー(J)。衝突で吸収したエネルギーでダメージを決める。
  - 吸収エネルギー E = J² / (2μ)。J は衝突の力積、μ は換算質量 m₁m₂/(m₁+m₂)。動かない物(Rigidbody 無し・Kinematic)の質量は無限大とみなす
  - ダメージ = (E − しきい値)× 倍率。しきい値以下はノーダメージ
  - そっと扱えば壊れない。速い物ほど強い(弾 2kg・25m/s は 625J、歩いてぶつかったプレイヤーは約 120J)
  - 軽い物に重い物がゆっくり当たっても μ は軽い方に近くなるので、押しただけでは壊れない
- 衝突のコールバックでは足し算だけして、HealthService の Tick でまとめて1回ダメージにする(同じフレームに何度ぶつかっても判定は1回)。
- 触れ続けている間(OnCollisionStay)は判定しない。置いた重さは仕事をしないのでエネルギーは 0。押し付け続けて潰す挙動は、荷重のモデルを決める時に扱う(§7)。
- `instantKillEnergy` 以上なら一撃で 0(ガラス向け)。
- 割れる物(Breakable)の最大体力は「割れるのに必要なエネルギー」E_c = 靭性 G × 体積^(2/3) × `strengthMultiplier`(`autoHealth`、既定で有効)。
  - V^(2/3) は断面積の目安。質量は L³、E_c は L² で増えるので、大きい物ほど自分の重さで落ちた時に割れやすい
  - 靭性の既定値: ガラス 15、木 300、石 800 J/m²(ゲームの密度に合わせた値。ホテルの梁は 3m 落ちると割れ、柱は弾2発)
- 体力を 0 にした一撃の余り(`DamageInfo.overkill`)で割れ方が変わる(§4)。
- 回復: 最後のダメージから `regenDelay` 秒後、毎秒 `regenPerSecond` ずつ回復する。HealthService は体力が減っている物だけを処理する。
- 1日の切り替わりでの全回復: 未実装(1日の長さなどは後で決める。`Health.ResetToFull()` を呼べばよい形にしてある)。

## 4. 壊れ方(Breakable)

| 素材 | 割れ方 | 特徴 |
|---|---|---|
| 木 | 3D ボロノイ、木目方向に4倍細長い | ささくれ・割り箸状。中くらいに飛び散る |
| 石 | 3D ボロノイ | ほぼ飛び散らず、その場で崩れる |
| ガラス | 衝突点中心の 2D ボロノイ + 押し出し | 広く砕け散る。破片はもう一度割れると消える |

- 破片は元のメッシュをそのまま切った形で、組み合わせると元に戻る。外側の UV・法線は元のまま、切り口だけ新しく作る。
- 切り口は別のサブメッシュで、素材ごとの断面用マテリアル(`interiorMaterial`)を割り当てられる。UV チャンネル3 に元の物体の座標(立体テクスチャ用)と縁からの近さが入る。
- 衝突点の近くほど細かく割れる。弾けるのは衝突点のすぐ近くだけで、離れた塊は重力で崩れる。
- **欠ける・穴が開く・折れる**(木・石。素材の `chipping`、物ごとの `allowChipping`):
  - 体力が 0 になっても全体は砕けず、衝突点から半径 r の中だけが外れて破片になる。r = `chipRadiusScale` × V^(1/3) × √(1 + 余り ÷ 割れるエネルギー)
  - 弱い一撃は表面が欠け、強い一撃は穴が開く。r が物体をほぼ覆えば今まで通り全体が砕ける
  - 外れなかった部分は、切り口でつながっている塊ごとに1つの物として残り、また欠けられる(割れるエネルギーは残った体積で決め直す)
  - 割れてできた物は自分の形を凸の塊の集まりとして覚えていて、次はそれを切る。穴の開いた床を割っても、穴が切り口で埋まらない(→ [physics/02 §5](physics/02_voronoi_fracture.md))
  - 柱・梁は断面全体が外れると2つに折れる。建物の部材なら、構造グラフが残った塊を元の部材と置き換えて、立つか落ちるかを決める(折れた柱の上半分・片側だけに載った梁の片割れは落ちる)
  - 部材でない動かない物は、一番下の塊だけがその場に残り、他は落ちる
- 大きい破片はさらに割れる(元の物体から2回まで)。小さすぎる破片(10cm角未満)は作らない。
- 処理の予算:
  - 破壊を始めるのは1フレーム20件まで。メッシュ作成と入れ替えは1フレーム2msまで(超えた分は次のフレーム)
  - シーンに残せる破片は500個まで。超えたら古い順に消える
  - 消える時はメッシュ・マテリアルも破棄する
- 切り出しの計算は Burst ジョブで並列に行う。当たり判定の cook もジョブで済ませる。計算中も元の物体は動き続け、全部そろったら1フレームで入れ替える。

## 5. 建物の構造(StructuralMember)

「この柱を抜いたら、この一角は終わる」。**荷重は計算せず、支えのつながりだけを見る。**

- 部材同士が触れていると自動でつながる(載っている/横)。地面に触れている部材が起点。
- 支えの種類は最初の配置で決まる。
  - 最初に何かの上に載っていた部材は、下からの支えだけを数える
  - 最初から横付けだった部材は、横の取り付けも数える(2段まで)
- 壊れ方の大きさ(部材ごと):
  - **小さく**(既定): 支えが全部消えた時だけ落ちる。柱・間仕切り向け
  - **大きく**: 最初にあった支えが1つでも消えたら落ちる。梁・床向けで、連鎖する
- 落ちると決まった部材は 0.15〜0.45 秒震えてから落ちる。落ちた先で当たれば体力が減って割れる。
- 立っている部材は Kinematic(物理の負荷ほぼ無し)。
- エディタでの確認: メニュー **Chaos Hotel > 構造のつながりを表示**(紫=大きく、緑=小さく、赤=落ちる)。
- 作り方のコツ:
  - 区切りたい所は3cm以上離す
  - 梁は区画ごとに分ける
  - 間仕切りは天井から離す
- サンプル: `HotelBlockBuilder`(3階建て、2×2区画)、`StructureTestBuilder`(2階建て)。コンポーネント名を右クリックして生成する(パッケージの `Samples/`)。

## 6. 全体の構成と、VContainer・Burst の役割

物理まわりは UPM の埋め込みパッケージ `Packages/com.chaoshotel.physics/`(asmdef `ChaosHotel.Physics`)にまとめてあり、友人のプロジェクトにもそのまま渡せる。ゲーム側(プレイヤー・カメラ・検証用の道具・LifetimeScope)は `Assets/script/`(asmdef `ChaosHotel.Game`)に残す。

| 場所 | 名前空間 | 中身 |
|---|---|---|
| `Runtime/`(直下) | `ChaosHotel.Physics` | `RegisterChaosPhysics()`、`ChaosPhysicsServices` |
| `Runtime/Fracture/` | `ChaosHotel.Physics.Fracture` | Breakable、ボロノイ + Burst、ガラス、破片、`FractureShaders` |
| `Runtime/Health/` | `ChaosHotel.Physics.Damage` | Health、ImpactDamage、HealthService(`Health` クラスと名前空間の衝突を避けて Damage) |
| `Runtime/Structure/` | `ChaosHotel.Physics.Structure` | StructuralMember、StructureGraph、StructureService |
| `Runtime/Grab/` | `ChaosHotel.Physics.Grab` | Grabber、GrabberMouseInput、Grabbable |
| `Editor/` | `ChaosHotel.Physics.Editor` | StructurePreview |
| `Samples/` | `ChaosHotel.Physics.Samples` | HotelBlockBuilder、StructureTestBuilder |

```
VContainer(GameLifetimeScope → builder.RegisterChaosPhysics())
  ├─ FractureService  (ITickable) 破壊の順番待ち・時間の予算内での段階処理・破片数の上限
  ├─ StructureService (ITickable) 支えのグラフ
  └─ HealthService    (ITickable) 体力の自然回復
  → 起動時に、シーン内の Breakable / StructuralMember / Health に [Inject] で渡す
  → 同じサービスを ChaosPhysicsServices にも置く(実行中に生まれた物は、Start などでここから拾う)
```

**VContainer の役割:「サービスを1つだけ作って、必要なコンポーネントに配る」係**
- FractureService などは MonoBehaviour ではない普通の C# クラス。`ITickable` を実装すると VContainer が毎フレーム `Tick()` を呼ぶ。シーンに Update を持つ管理オブジェクトを置かずに済む。
- 登録はパッケージの拡張メソッド `builder.RegisterChaosPhysics()` にまとめてある。GameLifetimeScope はこれを呼ぶだけ。
- シーンに置いた Breakable などには、起動時に `[Inject] Construct(...)` でサービスが渡される。割れて後から生まれた破片には、親が自分のサービスを手で渡す。
- 起動時の注入はシーンにある(アクティブな)物にしか届かないので、コンテナを作った時に `ChaosPhysicsServices`(static)にも同じサービスを置く。`[Inject]` で渡されていない Breakable / StructuralMember / Health(実行中に Instantiate した物、起動時に非アクティブだった物)は、Start(Breakable は割れる時にも)でここから拾う。スコープが破棄されたら空にする。
- 利点:
  - シングルトンや FindObjectOfType に頼らない(static な参照は、注入が届かない物のための予備)
  - サービスを差し替え・テストしやすい
  - 数千個の物が Update を持たずに済む
- 注意: LifetimeScope(`RegisterChaosPhysics()`)がシーンに無いとサービスは null。その場合、破壊はその場で実行され、上限と回復は無効になり、StructuralMember は警告を出す。
- ドメインをリロードしない設定(Enter Play Mode Options)への対策として、static な状態(`Health.AnyDamaged`、`StructureService.DebugLog`、素材の既定値のキャッシュ、`ChaosPhysicsServices`)は `[RuntimeInitializeOnLoadMethod(SubsystemRegistration)]` で Play の開始時に初期化する。
- URP の無いプロジェクトでも動くよう、コードで作るマテリアルのシェーダーは `FractureShaders.DefaultLit`(URP/Lit → Standard → 色だけ出る簡単なシェーダーの順に探す)を使う。

**Burst の役割:「重い数値計算を、ネイティブの速さでワーカースレッドで動かす」係**
- 3D ボロノイの切り出し(`FractureCellJob`)だけに使っている。セル1個につきジョブ1個を並列に走らせる。
- `[BurstCompile]` を付けたジョブは C# から最適化されたネイティブコードに変換される。SIMD も使われ、通常の C#(Mono)より大幅に速い。
- Job System がワーカースレッドに分散するので、メインスレッドは止まらない。
- 制約:
  - ジョブの中ではクラス・Unity の API(Mesh など)が使えない。データは NativeArray / NativeList / 構造体で渡す
  - Mesh を作るのはジョブ完了後のメインスレッド
  - ネイティブメモリは自分で Dispose する。途中で物体が消えた場合も含めて `VoronoiFractureTask.Dispose()` が行う

## 7. 未決定・課題

- 押し付け続けて潰す挙動(OnCollisionStay を判定に入れる / 荷重のモデル)をどうするか(§3)
- 構造グラフは外枠の箱(AABB)で判定するので、穴の開いた壁・欠けた柱も元と同じ外枠として扱われる(穴の分だけ支えが弱くなる、は表せない)
- 曲がる・へこむ(鉄などの展性)、跳ね返す(弾性)素材の応じ方。`Breakable.OnHealthDepleted` で素材ごとに分ける場所だけ用意してある
- 元のメッシュが最初からへこんでいる物(L字など)は、最初の1回はメッシュ全体を1つの塊として切るので、切り口がへこみを埋めることがある(凸分解して持たせるのは後回し)
- 重い物を引きずるとプレイヤーが引っ張られる(§2)
- 1日の切り替わりでの体力の全回復(§3)
- シーンの高さ22mの既存キューブが倒れて、ホテル棟に当たる
- 当たり判定の生成のジョブ化、破片のプール、ガラスの元UVの引き継ぎ(→ [physics/05_tuning.md](physics/05_tuning.md))
