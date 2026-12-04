# 03. 破片の生成と入れ替え

## 破壊の予算(FractureService)

```csharp
public const int MaxBreaksPerFrame = 20;
```

`Breakable.RequestBreak` はキューに積むだけ。`Tick()` が1フレーム最大20件 `ExecuteBreak()` を呼ぶ。
建物が連鎖的に崩れて100個の部材が同時に割れても、5フレームに分散される。VContainer の `ITickable` なので MonoBehaviour の Update を使わない。

LifetimeScope(`builder.RegisterChaosPhysics()`)がシーンに無い場合は、従来どおりその場で割れる(単体テスト用のシーンでも動く)。
起動時の注入が届かなかった Breakable(実行中に Instantiate した物など)は、Start と割れる時に `ChaosPhysicsServices.Fracture` から FractureService を拾うので、スコープがあれば同じ順番待ちに入る。

## 割れ方の選択(Breakable.ExecuteBreak)

| 条件 | 割れ方 | 計算 |
|---|---|---|
| `isFragment`(ガラスの破片) | 新しい破片を作らず消える | — |
| プロファイルが `GlassPanel` | 2Dボロノイ+押し出し(`GlassFracture`) | 同じフレームで即座に |
| MeshFilterが無い | 箱分割+ゴツゴツした凸包(`ChunkFracture`) | 同じフレームで即座に |
| それ以外 | 3Dボロノイ(`VoronoiFracture` + Burst) | 数フレームかけて裏で |

素材ごとの数値は `FractureMaterialProfile`(ScriptableObject)。Breakable に設定しなければ Wood / Glass / Stone の既定値を使う。

## 入れ替え(Breakable.SpawnPieces)

ボロノイの計算は**割れた瞬間の姿勢**で行うが、計算中も物体は動いている。全部の破片がそろったら、1フレームで一斉に入れ替える。

```
Δ回転 = 今の回転 × 割れた瞬間の回転⁻¹
破片の位置 = 今の位置 + Δ回転 × (計算した中心 - 割れた瞬間の位置)
破片の回転 = Δ回転            ← 頂点はワールド軸で作ってあるので、元の回転は掛けない(二重回転のバグ)
破片の速度 = rb.GetPointVelocity(破片の位置)   ← 回転しながら飛んでいる物も自然に分かれる
```

## 破片の組み立て(FragmentFactory)

### マテリアル
- 1回の破壊につき1つだけ複製して、全破片で共有する(複製の数を減らす)。
- TextMeshPro のシェーダーはフォントアトラスから文字をくり抜くので、破片が全部透明になる → 文字色を引き継いだ URP/Lit に差し替え(元のマテリアルが無い時も同じ。シェーダーは `FractureShaders.DefaultLit` で、URP の無いプロジェクトでは Standard などに切り替わる)。
- Alpha Clipping を切る(切り口の平面投影UVがテクスチャの透明部分を指すと穴が開く)、Cull Off(両面描画)。
- ガラスはアルファを素材の値に、それ以外は不透明に戻す。

### 当たり判定: 凸MeshCollider + 2mm内側
- **箱で代用しない**。斜めに切れた破片の外枠の箱同士が大きく重なり、生成した瞬間に押し離し合って爆発した(石が崩れる時に吹っ飛ぶ原因だった)。
- 見た目のメッシュの各頂点を法線の逆向きに `min(2mm, 一番短い辺×10%)` だけ動かしたメッシュを、凸コライダーにする。ぴったり噛み合った破片同士が接触判定の余白の分だけ押し合わない。

### 物理
- 質量 = 密度 × 体積(下限0.05)。密度は元の物体のRigidbodyがあれば `mass / 体積`、無ければ素材の既定値。**割れても総重量が変わらない**。
- **距離で急に減衰する爆発力**:
  ```
  falloff = (1 - 距離 / blastRadius)²   (0〜1にclamp)
  AddExplosionForce(explosionForce × falloff, 衝突点, blastRadius)
  ```
  衝突点のすぐ近くの欠片だけが弾け、大きな塊は噛み合ったまま残る。支えを失った所から、重力で切り口を滑り落ちて崩れる。石は `explosionForce 0.1 / blastRadius 0.1` で、ほぼその場で崩れる。
- 全ての破片に `Grabbable` を付ける(残骸は拾える)。

## 再分割

大きい破片はさらに割れる(`ConfigureChild`)。

- 条件: `splitDepth + 1 < maxSplitDepth`(既定2 = 元の物体 → 破片 → もう1回まで)かつ一番長い辺 ≥ `minSplitSize`
- 子の分割数 = `round(fragmentCount × √(子の体積 / 元の体積))`(2〜fragmentCount)。√をとらないと、ほとんどの破片が最低値の2に張り付く。
- ガラスの破片は `isFragment = true`。もう一度強い衝撃を受けると、新しい破片を作らず消える(細かいガラスが無限に増えない)。

## ガラス(GlassFracture)

1. 外形の一番薄い軸を厚み方向とみなす。
2. 衝突点を板の平面上の2D座標にし、そこを1つ目の種、残りは `random²` で衝突点の周りに偏らせる。
3. 板の長方形を、他の全ての種との垂直二等分線で順にクリップ(2DのSutherland-Hodgman)→ 各セル。
4. セルを厚み方向に押し出して、表・裏・側面のメッシュにする。

課題: 元のUVを引き継がない(平面投影)。
