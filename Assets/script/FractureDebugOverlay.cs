using System.Collections.Generic;
using UnityEngine;
using ChaosHotel.Physics;

// 検証用: 画面左上に、フレーム時間と破壊の処理状況を出す
// 連鎖崩壊などで処理落ちしていないか(フレーム時間の最大値)と、FractureService の予算で分散されている様子
// (順番待ち → 割れる途中 → 破片)を見るためのもの
public class FractureDebugOverlay : MonoBehaviour
{
    [Tooltip("フレーム時間の最大値を、何秒の間で見るか")]
    public float peakWindow = 2f;

    readonly Queue<(float time, float ms)> samples = new Queue<(float, float)>();
    float smoothedMs;

    void Update()
    {
        float ms = Time.unscaledDeltaTime * 1000f;
        smoothedMs = Mathf.Lerp(smoothedMs, ms, 0.1f);
        samples.Enqueue((Time.unscaledTime, ms));
        while (samples.Count > 0 && Time.unscaledTime - samples.Peek().time > peakWindow) samples.Dequeue();
    }

    void OnGUI()
    {
        float peak = 0f;
        foreach (var s in samples) peak = Mathf.Max(peak, s.ms);

        var fracture = ChaosPhysicsServices.Fracture;
        string text = $"frame {smoothedMs:F1} ms  (max {peak:F1} ms / {peakWindow:F0}s)";
        text += fracture != null
            ? $"\nqueued {fracture.QueuedCount}  in-flight {fracture.InFlightCount}  debris {fracture.DebrisCount}/{ChaosHotel.Physics.Fracture.FractureService.MaxDebris}"
            : "\nFractureService なし(LifetimeScope が無い)";
        text += "\nLMB: grab  RMB: shoot  wheel: bullet speed  F: fly/walk  Esc: cursor";
        GUI.Label(new Rect(10, 10, 460, 64), text, GUI.skin.box);
    }
}
