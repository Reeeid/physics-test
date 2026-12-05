# Chaos Hotel Physics

「掴む・壊す・建物が崩れる」を扱う Unity 用の物理まわりの部品です。

- **破壊**(`ChaosHotel.Physics.Fracture`): 体力が0になった物を、元のメッシュのまま3Dボロノイで切り分ける(Burst ジョブ)。ガラスは2Dボロノイ。
- **体力**(`ChaosHotel.Physics.Damage`): 体力・衝突の衝撃によるダメージ・自然回復。物・客・プレイヤーで共通。
- **構造**(`ChaosHotel.Physics.Structure`): 建物の「何が何を支えているか」のグラフ。柱を抜くと、その一角が連鎖して崩れる。
- **掴む**(`ChaosHotel.Physics.Grab`): カメラの正面の物を、バネ-ダンパーでつまんで持つ。

仕組みの詳細は、元のプロジェクトの `docs/`(spec.md / api_reference.md / physics/)を参照してください。

## 必要なもの

- Unity 6000.4 以降
- URP 推奨(破片・サンプルのマテリアルは URP/Lit で作る。URP が無い時は Standard などに切り替わるが、見た目は確認していない)
- VContainer 1.19.0(下の手順で入れる)
- Burst / Collections / Mathematics(このパッケージの依存として自動で入る)
- Input System(任意。入っていれば、左クリックで掴む `GrabberMouseInput` が使える。無ければ自分の入力から `Grabber` を呼ぶ)
- プロジェクトの設定(既定の手触りはこの値で調整してある)
  - Project Settings > Physics > Gravity の Y を **-6**
  - Project Settings > Physics > **Default Max Depenetration Velocity を 3**
  - (Input System を使うなら)Project Settings > Player > Active Input Handling に **Input System** を含める

## 導入手順

### 1. VContainer を入れる

VContainer は git の URL で配布されていて、パッケージの `dependencies` には書けません。先に `Packages/manifest.json` の `dependencies` に足してください。

```json
{
  "dependencies": {
    "jp.hadashikick.vcontainer": "https://github.com/hadashiA/VContainer.git?path=VContainer/Assets/VContainer#1.19.0",
    ...
  }
}
```

(Window > Package Manager の「+ > Install package from git URL...」に同じ URL を入れても同じです)

### 2. このパッケージを入れる

どちらかの方法で入れます。

- **フォルダごとコピー**: `com.chaoshotel.physics` フォルダを、自分のプロジェクトの `Packages/` の下に置く(埋め込みパッケージになり、中身を直接書き換えられる)
- **git の URL**: リポジトリに置いてある場合は `Packages/manifest.json` に
  ```json
  "com.chaoshotel.physics": "https://<リポジトリのURL>.git?path=Packages/com.chaoshotel.physics"
  ```

## 最小構成の作り方

### 1. LifetimeScope にサービスを登録する

シーンに空の GameObject を置き、次のような `LifetimeScope` を付けます。

```csharp
using VContainer;
using VContainer.Unity;
using ChaosHotel.Physics;

public class GameLifetimeScope : LifetimeScope
{
    [UnityEngine.SerializeField] ChaosPhysicsSettings physicsSettings; // 省略可(空なら既定値)

    protected override void Configure(IContainerBuilder builder)
    {
        builder.RegisterChaosPhysics(physicsSettings);
    }
}
```

全体の調整値(処理の予算・破片の上限・建物が崩れる間合い)は `ChaosPhysicsSettings` アセットにまとめてあります(Assets > Create > Chaos Hotel > Physics Settings)。渡さなければ既定値です。

`RegisterChaosPhysics()` がやること:

- `FractureService`(破壊の順番待ち・破片数の上限)、`StructureService`(支えのグラフ)、`HealthService`(自然回復)を `ITickable` として登録する
- 起動時に、シーンにある `Breakable` / `StructuralMember` / `Health` へサービスを渡す
- 実行中に `Instantiate` した物もサービスを使えるよう、`ChaosPhysicsServices` にも参照を置く(スコープが破棄されたら空にする)

スコープが無いシーンでも動きますが、破壊はその場で実行され(1フレームの件数の上限なし)、破片数の上限と自然回復は効かず、`StructuralMember` は警告を出して崩れなくなります。

### 2. 壊れる物: `Breakable`

MeshFilter / MeshRenderer / Collider の付いた物に `Breakable` を付けます。`Health` と `ImpactDamage` も自動で付きます。

- `fragmentMaterial`: Wood / Glass / Stone(素材ごとの既定の割れ方)
- `Health.maxHealth` と `ImpactDamage.damageThreshold` で丈夫さを決める(しきい値以下の衝撃はノーダメージ)
- 動く物にするなら Rigidbody を付ける。拾えるようにするなら `Grabbable` も付ける

### 3. 建物の部材: `StructuralMember`

柱・梁・床・壁などに `StructuralMember` を付けます(`Breakable` も付けておくと、落ちた先で割れます)。

- 地面は Rigidbody の無い Collider にする。触れている部材が支えの起点になる
- 梁・床は `collapse = Large`(支えが1つでも消えたら落ちる)、柱は `Small`(既定)
- メニュー **Chaos Hotel > 構造のつながりを表示** で、Play しなくても支えの状態を確認できる
- 試しに建物を作るなら `Samples/` の `HotelBlockBuilder` / `StructureTestBuilder` を空の GameObject に付けて、コンポーネント名を右クリック >「ホテル棟を生成」/「テスト用の建物を生成」

### 4. 掴む: `Grabber`

Main Camera(Camera の付いた GameObject)に `Grabber` を1つだけ付けます。

- 左クリックを押している間、正面の物を掴む(入力は `GrabberMouseInput`。Input System がある時だけ使え、付いていなければ `Grabber` が自動で付ける)
- 掴めるのは `Grabbable` の付いた Rigidbody(20kg 以下)と、引き抜ける建物の部材
- 別の入力で操作したい時は、`GrabberMouseInput` を無効にして、自分の入力から `Grabber.UpdateAim()`(毎フレーム)/ `TryGrab()` / `Release()` を呼ぶ。自分の入力を自動で付けさせたい時は、シーンの読み込みより前に `Grabber.DefaultInput = typeof(自分の入力)` を入れる

### 5. ゲーム側で反応する: イベント

- `Breakable.Broken` / `Breakable.AnyBroken`: 割れた・欠けた時(`BreakInfo` に衝突点・余ったエネルギー・素材・生成した破片と残った塊)
- `Health.Damaged` / `Died` / `Health.AnyDamaged`: ダメージを受けた・体力が 0 になった時
- `StructuralMember.SupportLost` / `Detached`(と `AnySupportLost` / `AnyDetached`): 部材が支えを失った(きしみ始めた)・落ち始めた時
- `StructureService.SupportLost`: 1回の計算で支えを失った部材をまとめて(連鎖崩壊の規模)

```csharp
Breakable.AnyBroken += (breakable, info) =>
{
    if (info.Chipped) PlayChipSound(info.impactPoint);
    else PlayShatterSound(info.impactPoint, info.excessEnergy);
};
```

`Any～` の static イベントは Play の開始時に空になります(ドメインをリロードしない設定でも、前回の購読が残らないように)。

## フォルダ構成

```
Runtime/                ChaosHotel.Physics(asmdef)
  ChaosPhysicsContainerBuilderExtensions.cs   RegisterChaosPhysics(settings)
  ChaosPhysicsServices.cs                     サービスの static な参照
  ChaosPhysicsSettings.cs                     全体の調整値(ScriptableObject)
  AssemblyInfo.cs                             内部の部品は internal(Editor / Samples / Tests にだけ見せる)
  Fracture/   Breakable、ボロノイ + Burst ジョブ、ガラス、破片の生成と破棄、FractureShaders
  Health/     Health、ImpactDamage、HealthService(名前空間は ChaosHotel.Physics.Damage)
  Structure/  StructuralMember、StructureGraph、StructureService
  Grab/       Grabber、Grabbable
    InputSystem/  ChaosHotel.Physics.InputSystem(asmdef。Input System がある時だけ)GrabberMouseInput
Editor/                 ChaosHotel.Physics.Editor(asmdef)  構造のつながり表示
Tests/Editor/           ChaosHotel.Physics.Tests(asmdef)   EditMode テスト(Window > General > Test Runner)
Samples/                ChaosHotel.Physics.Samples(asmdef) サンプルの建物を生成するコンポーネント
```

体力の名前空間が `Health` ではなく `Damage` なのは、`Health` クラスと同じ名前の名前空間にすると、型の名前が名前空間と衝突するためです。
