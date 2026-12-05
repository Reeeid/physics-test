using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using ChaosHotel.Physics.Fracture;
using Random = UnityEngine.Random; // Unity.Mathematics にも Random があるので、こちらを使うと明示する

namespace ChaosHotel.Physics.Tests
{
    // 大きな壁を同じ乱数で何度も欠けさせ、形が壊れていかないかを確かめる
    //   ・凸の塊がどれも閉じている(面の向きの総和が 0)… 面の張り直しで凸でない面を凸包で張ると、閉じなくなった(→ docs/physics/02 §5)
    //   ・欠けるたびに体積が減る(増えない)… 閉じていない塊を切り直すと、体積が増えていった
    //   ・当たった所の近くだけ切り直しても、全部切り直した時と同じ形になる
    public class RepeatedChipTests
    {
        const float ChipRadius = 0.25f;
        static readonly Vector3 WallCenter = new Vector3(100f, 0f, 0f);
        static readonly Vector3 WallSize = new Vector3(4f, 3f, 0.25f); // 体積 3m³

        // 欠けさせた後の、残った塊の体積を1回ごとに返す。sliceScale = 切り直す範囲(欠ける半径の何倍か。0 = 全部)
        static List<float> ChipRepeatedly(int times, float sliceScale, List<string> problems)
        {
            Random.InitState(1234);
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.transform.position = WallCenter;
            go.transform.localScale = WallSize;
            var mesh = go.GetComponent<MeshFilter>().sharedMesh;
            var bounds = go.GetComponent<Renderer>().bounds;
            var worldToSolid = go.transform.worldToLocalMatrix;
            var impact = WallCenter - new Vector3(0f, 0f, WallSize.z * 0.5f);

            var task = new VoronoiFractureTask();
            task.Schedule(FractureMeshUtility.GetWorldVertices(go.transform, mesh), mesh.triangles,
                VoronoiFracture.GenerateChipSeeds(impact, bounds, 12, ChipRadius), bounds, Vector3.right, 1f);
            var pieces = task.Complete(3f, 1e-5f, worldToSolid,
                new VoronoiFractureTask.ChipRequest { impactPoint = impact, radius = ChipRadius }, out var parts);
            Object.DestroyImmediate(go);
            DestroyMeshes(pieces, null);

            var volumes = new List<float> { TotalVolume(parts) };
            CheckClosed(parts, 0, problems);
            for (int it = 1; it <= times; it++)
            {
                // 一番大きな塊を次に欠けさせる
                int best = 0;
                for (int i = 1; i < parts.Count; i++) if (parts[i].volume > parts[best].volume) best = i;
                var part = parts[best];

                var sources = new List<NativeArray<FractureVertex>>();
                var b = new Bounds(part.center, Vector3.zero);
                foreach (var cell in part.convexCells)
                {
                    var array = new NativeArray<FractureVertex>(cell.triangles, Allocator.Persistent);
                    for (int i = 0; i < array.Length; i++)
                    {
                        var v = array[i];
                        v.position += (float3)part.center; // 塊の形は中心が原点・軸はワールド
                        array[i] = v;
                        b.Encapsulate(v.position);
                    }
                    sources.Add(array);
                }
                DestroyMeshes(null, parts);

                impact = WallCenter + new Vector3(Random.Range(-1.6f, 1.6f), Random.Range(-1.2f, 1.2f), -WallSize.z * 0.5f);
                task = new VoronoiFractureTask();
                task.Schedule(sources, VoronoiFracture.GenerateChipSeeds(impact, b, 12, ChipRadius), b, Vector3.right, 1f,
                    impact, ChipRadius * sliceScale);
                pieces = task.Complete(part.volume, 1e-5f, worldToSolid,
                    new VoronoiFractureTask.ChipRequest { impactPoint = impact, radius = ChipRadius }, out parts);
                DestroyMeshes(pieces, null);

                volumes.Add(TotalVolume(parts));
                CheckClosed(parts, it, problems);
            }
            DestroyMeshes(null, parts);
            return volumes;
        }

        static float TotalVolume(List<FracturePart> parts)
        {
            float v = 0f;
            foreach (var p in parts) v += p.volume;
            return v;
        }

        // 閉じた立体なら、面積 × 外向きの法線 の総和は 0 になる(三角形が T 字につながっていても成り立つ)
        static void CheckClosed(List<FracturePart> parts, int iteration, List<string> problems)
        {
            foreach (var part in parts)
                for (int c = 0; c < part.convexCells.Length; c++)
                {
                    var tris = part.convexCells[c].triangles;
                    Vector3 sum = Vector3.zero;
                    float area = 0f;
                    for (int t = 0; t + 2 < tris.Length; t += 3)
                    {
                        Vector3 cross = Vector3.Cross((Vector3)tris[t + 1].position - (Vector3)tris[t].position,
                            (Vector3)tris[t + 2].position - (Vector3)tris[t].position);
                        sum += cross;
                        area += cross.magnitude;
                    }
                    if (area > 0f && sum.magnitude / area > 0.01f)
                        problems.Add($"{iteration}回目: 凸の塊 {c} が閉じていない(すき間の割合 {sum.magnitude / area:F3})");
                }
        }

        static void DestroyMeshes(List<FracturePiece> pieces, List<FracturePart> parts)
        {
            if (pieces != null) foreach (var p in pieces) Object.DestroyImmediate(p.mesh);
            if (parts != null)
                foreach (var p in parts)
                {
                    Object.DestroyImmediate(p.mesh);
                    foreach (var c in p.colliders) Object.DestroyImmediate(c);
                }
        }

        [Test]
        public void RepeatedChipsKeepConvexCellsClosedAndVolumeShrinking()
        {
            var problems = new List<string>();
            var volumes = ChipRepeatedly(5, 3f, problems);

            Assert.That(volumes[0], Is.LessThanOrEqualTo(3f + 1e-3f), "最初の1回で体積が元より増えた");
            for (int i = 1; i < volumes.Count; i++)
                Assert.That(volumes[i], Is.LessThanOrEqualTo(volumes[i - 1] + 1e-4f), $"{i}回目で体積が増えた: {volumes[i - 1]} → {volumes[i]}");
            Assert.That(problems, Is.Empty, string.Join("\n", problems));
        }

        [Test]
        public void LocalReslicingMatchesFullReslicing()
        {
            var full = ChipRepeatedly(4, 0f, new List<string>());
            var local = ChipRepeatedly(4, 3f, new List<string>());
            for (int i = 0; i < full.Count; i++)
                Assert.That(local[i], Is.EqualTo(full[i]).Within(1e-3f), $"{i}回目の体積が違う");
        }
    }
}
