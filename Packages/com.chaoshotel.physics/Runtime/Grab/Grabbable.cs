using UnityEngine;

namespace ChaosHotel.Physics.Grab
{
    // 掴める物に付けるマーカー。Rigidbodyがあっても、これが無いとGrabberは掴まない
    [RequireComponent(typeof(Rigidbody))]
    public class Grabbable : MonoBehaviour
    {
        public float maxSpeed = 10f; // 衝突や爆発力などどんな原因でも、これ以上の速さにはならないようにする安全弁
        public float maxDepenetrationSpeed = 2f; // 物体同士が重なり込んだ時に引き離す速さの上限(初期値は非公開のまま100前後あり、これが暴発的な吹っ飛びの原因になりやすい)

        void Awake()
        {
            var rb = GetComponent<Rigidbody>();
            rb.maxLinearVelocity = maxSpeed;
            rb.maxDepenetrationVelocity = maxDepenetrationSpeed;

            // 破片のような小さい物が積み重なるとデフォルト設定(反復回数が少ない)だと振動しやすいので上げる
            rb.solverIterations = 12;
            rb.solverVelocityIterations = 4;
            rb.sleepThreshold = 0.01f; // 小さい震えが続いて寝付けない(ジッターし続ける)のを防ぎやすくする
        }
    }
}
