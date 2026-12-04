using UnityEngine;

// テスト用の文字ラベルを、常にカメラの方へ向ける(どこから見ても読めるように)
public class LabelBillboard : MonoBehaviour
{
    void LateUpdate()
    {
        var cam = Camera.main;
        if (cam == null) return;
        // TextMesh は手前(-Z)から見て正しく読めるので、カメラと同じ向きにする(カメラの方を「向く」と左右が反転する)
        transform.rotation = Quaternion.LookRotation(transform.position - cam.transform.position);
    }
}
