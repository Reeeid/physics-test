using System.Runtime.CompilerServices;

// 破壊の計算・構造グラフなどの内部の部品は internal にしてある(友人のプロジェクトから触れるのは、部品として付けるコンポーネントと設定だけ)
// パッケージの中のエディタ拡張・サンプル・テストからは内部も使えるようにする
[assembly: InternalsVisibleTo("ChaosHotel.Physics.Editor")]
[assembly: InternalsVisibleTo("ChaosHotel.Physics.Samples")]
[assembly: InternalsVisibleTo("ChaosHotel.Physics.Tests")]
