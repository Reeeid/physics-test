using System.Collections.Generic;
using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 割れた・欠けた時の情報(Breakable.Broken / AnyBroken で渡す)
    // 座標・向きは、破片を生成した時点のワールド座標(割れる計算の間に元の物体が動いた分も反映してある)
    public struct BreakInfo
    {
        public Vector3 impactPoint;       // 割った衝突の位置
        public Vector3 impulse;           // 割った衝突の力積(N·s)。爆弾・ForceBreak で不明なら 0
        public float excessEnergy;        // 割れるのに使い切れずに余ったエネルギー(J)。大きいほど激しい割れ方
        public float volume;              // 割れる前の体積(m³)
        public FractureMaterialProfile profile; // 素材
        public IReadOnlyList<GameObject> fragments; // 外れて飛んだ破片
        public IReadOnlyList<GameObject> remains;   // 欠ける壊れ方で残った塊(元の物体の代わり)。全体が砕けた時は空

        public bool Chipped => remains != null && remains.Count > 0; // 欠けた(穴が開いた・折れた)か、全体が砕けたか
    }
}
