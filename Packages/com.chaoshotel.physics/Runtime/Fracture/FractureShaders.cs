using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // コードからマテリアルを作る時に使う、普通の不透明なシェーダー(破片の代わりの色、サンプルの建物、検証用の弾など)
    //
    // 以前は Shader.Find("Universal Render Pipeline/Lit") を直接呼んでいたので、URP の無いプロジェクトでは null になり、
    // new Material(null) で例外が出ていた。パッケージとして他のプロジェクトでも使えるよう、見つかるものを順に探す:
    //   1. URP/Lit  … このプロジェクト(URP)ではこれが使われる。今までと同じ見た目
    //   2. Standard … ビルトインのレンダーパイプライン
    //   3. それでも無ければ、ビルドに必ず含まれやすい簡単なシェーダー(色だけは出る)
    //   4. 最後の手段としてエラー表示用のシェーダー(ピンク)。null で例外を出して破片が出なくなるより、見た目がおかしい方が気づきやすい
    public static class FractureShaders
    {
        static readonly string[] Candidates =
        {
            "Universal Render Pipeline/Lit",
            "Standard",
            "Sprites/Default",
            "UI/Default",
            "Unlit/Color",
        };

        static Shader defaultLit;

        public static Shader DefaultLit
        {
            get
            {
                // 一度見つけたら使い回す(Shader.Find は名前で全シェーダーを探すので、破片を作るたびに呼ぶと無駄)
                if (defaultLit == null) defaultLit = FindDefaultLit();
                return defaultLit;
            }
        }

        static Shader FindDefaultLit()
        {
            foreach (var name in Candidates)
            {
                var shader = Shader.Find(name);
                if (shader != null) return shader;
            }

            Debug.LogWarning("FractureShaders: 使えるシェーダーが見つからないので、エラー表示用のシェーダーを使います");
            return Shader.Find("Hidden/InternalErrorShader");
        }
    }
}
