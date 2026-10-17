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
Assets/script/
  Breakable.cs, Grabber.cs, Grabbable.cs, PlayerController.cs, CameraLook.cs, Crosshair.cs, TestShooter.cs, GameLifetimeScope.cs
  Fracture/   破壊(FractureService, ボロノイ + Burst ジョブ, ガラス, 破片の生成と破棄)
  Health/     体力(Health, ImpactDamage, HealthService)
  Structure/  建物の構造(StructuralMember, StructureGraph, StructureService, サンプル生成)
  Editor/     StructurePreview(構造のつながり表示)
```
- 共有のサービス(`FractureService` / `StructureService` / `HealthService`)は VContainer の `ITickable`。`GameLifetimeScope` で登録し、`[Inject] Construct(...)` で渡す。
- MonoBehaviour は Unity との接点だけ。計算は static クラスや普通の C# クラスに分ける。

## Unity エディタの操作(Unity CLI)
- `C:\Users\Takumi\AppData\Local\Unity\bin\unity.exe` で、開いているエディタを操作できる(プロジェクトに `com.unity.pipeline` を入れてある)。
- C# は `unity --no-banner command --timeout 120 eval_file --result-only --file <path> --timeout 60` で実行する。初回は「Main thread operation timed out」で失敗しやすいので、数回やり直す。
- スクリプトを変えたら、eval で `UnityEditor.AssetDatabase.Refresh()` を実行し、`editor_status` で compiling が false になるまで待つ。
- `capture_scene_view` の保存先は必ず `Assets/Temp/` になる。使ったら消す。
- シーンの保存はユーザーに確認してから。
