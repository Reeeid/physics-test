# Chaos Hotel

物理カオスなホテルゲームの Unity プロトタイプ(CAPCOM GAMES COMPETITION 2027 向け)。範囲は「掴む・壊す・建物が崩れる」。

## 最初に読むもの
- [docs/spec.md](docs/spec.md): 仕様(操作・掴む・体力・壊れ方・構造・VContainer と Burst の役割・未決定事項)
- [docs/api_reference.md](docs/api_reference.md): クラスごとの公開 API
- [docs/physics/](docs/physics/README.md): 仕組みの詳細(掴む/衝撃、ボロノイと Burst、破片、構造グラフ、調整値)

## 進め方
- 返答・説明・コードのコメントはすべて日本語。コメントは既存コードと同じく、仕組みと「なぜそうしたか」を丁寧に書く。
- 方針が複数ある設計・手触りの変更は、案とトレードオフを示して承認を得てから実装する。
- 体力の判定を力積からエネルギーに変えるか、など未決定の事項は [docs/spec.md §7](docs/spec.md) を参照。勝手に決めない。
- 仕組みを変えたら、docs(spec / api_reference / physics)も合わせて更新する。

## 構成
```
Packages/com.chaoshotel.physics/   友人に渡せる UPM の埋め込みパッケージ(物理まわり。README.md に導入手順)
  Runtime/     asmdef ChaosHotel.Physics
    ChaosPhysicsContainerBuilderExtensions.cs  builder.RegisterChaosPhysics()(サービスの登録とシーンへの注入)
    ChaosPhysicsServices.cs                    サービスの static な参照(実行中に生まれた物が拾う)
    ChaosPhysicsSettings.cs                    全体の調整値の ScriptableObject(処理の予算・破片の上限・崩れる間合い)。RegisterChaosPhysics(settings) で渡す
    AssemblyInfo.cs                            内部の部品を internal にし、Editor / Samples / Tests にだけ見せる(InternalsVisibleTo)
    Fracture/  破壊(Breakable, FractureService, ボロノイ + Burst ジョブ, 欠ける・穴・折れる, ガラス, 破片の生成と破棄, FractureShaders)  名前空間 ChaosHotel.Physics.Fracture
    Health/    体力(Health, ImpactDamage, HealthService)                                                          名前空間 ChaosHotel.Physics.Damage
    Structure/ 建物の構造(StructuralMember, StructureGraph, StructureService)                                      名前空間 ChaosHotel.Physics.Structure
    Grab/      掴む(Grabber, Grabbable)                                                                            名前空間 ChaosHotel.Physics.Grab
      InputSystem/  asmdef ChaosHotel.Physics.InputSystem  GrabberMouseInput(Input System がある時だけ読み込まれる)
  Editor/      asmdef ChaosHotel.Physics.Editor  StructurePreview(構造のつながり表示)
  Tests/Editor/ asmdef ChaosHotel.Physics.Tests  EditMode テスト(繰り返し欠けさせても形が閉じているか など)
  Samples/     asmdef ChaosHotel.Physics.Samples HotelBlockBuilder, StructureTestBuilder(サンプルの建物の生成)
Assets/script/  asmdef ChaosHotel.Game(ゲーム側。名前空間なし)
  PlayerController.cs, CameraLook.cs, Crosshair.cs, TestShooter.cs, PlayerProjectile.cs, GameLifetimeScope.cs
```
- 共有のサービス(`FractureService` / `StructureService` / `HealthService`)は VContainer の `ITickable`。`GameLifetimeScope` が `builder.RegisterChaosPhysics()` で登録し、起動時にシーンへ `[Inject] Construct(...)` で渡す。渡されなかった物(実行中に Instantiate した物など)は `ChaosPhysicsServices` から拾う。
- 体力の名前空間は `Health` クラスとの衝突を避けて `ChaosHotel.Physics.Damage`。名前空間 `ChaosHotel.Physics` の中では `Physics` が名前空間を指すので、Unity の物理は `UnityEngine.Physics.xxx` と書く。
- MonoBehaviour は Unity との接点だけ。計算は static クラスや普通の C# クラスに分ける。

## Unity エディタの操作(Unity CLI)
- `C:\Users\Takumi\AppData\Local\Unity\bin\unity.exe` で、開いているエディタを操作できる(プロジェクトに `com.unity.pipeline` を入れてある)。
- C# は `unity --no-banner command --timeout 120 eval_file --result-only --file <path> --timeout 60` で実行する。初回は「Main thread operation timed out」で失敗しやすいので、数回やり直す。
- スクリプトを変えたら、eval で `UnityEditor.AssetDatabase.Refresh()` を実行し、`editor_status` で compiling が false になるまで待つ。
- `capture_scene_view` の保存先は必ず `Assets/Temp/` になる。使ったら消す。
- シーンの保存はユーザーに確認してから。
