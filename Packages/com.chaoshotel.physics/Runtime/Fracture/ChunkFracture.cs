using System.Collections.Generic;
using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 予備の割れ方: 元メッシュの情報が無い物体用。外形の箱を分割し、各箱に収まるゴツゴツした塊を新しく作る
    internal static class ChunkFracture
    {
        struct Box
        {
            public Vector3 center;
            public Vector3 size;
        }

        public static List<FracturePiece> Build(Vector3 impactPoint, Bounds bounds, int count, float jitter)
        {
            var pieces = new List<FracturePiece>();
            foreach (var box in SplitIntoBoxes(bounds.size, Mathf.Max(1, count), impactPoint - bounds.center))
            {
                Mesh mesh = CreateChunkMesh(box.size, jitter);
                pieces.Add(new FracturePiece(mesh, bounds.center + box.center, box.size.x * box.size.y * box.size.z));
            }
            return pieces;
        }

        // 「衝突点に近くて大きい箱」を選んで一番長い辺で切る、を指定個数になるまで繰り返す
        // (衝突点の周りほど細かく、遠いほど大きな塊になる)
        static List<Box> SplitIntoBoxes(Vector3 size, int count, Vector3 impactLocal)
        {
            var boxes = new List<Box> { new Box { center = Vector3.zero, size = size } };

            while (boxes.Count < count)
            {
                int idx = 0;
                float bestScore = -1f;
                for (int i = 0; i < boxes.Count; i++)
                {
                    float volume = boxes[i].size.x * boxes[i].size.y * boxes[i].size.z;
                    float dist = Vector3.Distance(boxes[i].center, impactLocal);
                    float score = volume / (1f + dist);
                    if (score > bestScore) { bestScore = score; idx = i; }
                }

                var box = boxes[idx];
                boxes.RemoveAt(idx);

                int axis = 0;
                if (box.size[1] > box.size[axis]) axis = 1;
                if (box.size[2] > box.size[axis]) axis = 2;

                float r = Random.Range(0.35f, 0.65f); // 真ん中ではなく少しずらして切る
                float s = box.size[axis];

                Vector3 sizeA = box.size; sizeA[axis] = s * r;
                Vector3 sizeB = box.size; sizeB[axis] = s * (1f - r);
                Vector3 centerA = box.center; centerA[axis] -= s * (1f - r) * 0.5f;
                Vector3 centerB = box.center; centerB[axis] += s * r * 0.5f;

                boxes.Add(new Box { center = centerA, size = sizeA });
                boxes.Add(new Box { center = centerB, size = sizeB });
            }

            return boxes;
        }

        // 箱の角ではなく、球面上のランダムな方向に点を散らして楕円体っぽいゴツゴツした塊を作る
        // (立方体の角を少しずらすだけだと面が8つしかできず、箱っぽさが残ってしまう)
        static Mesh CreateChunkMesh(Vector3 size, float jitter)
        {
            Vector3 h = size * 0.5f;
            const int pointCount = 12;

            var points = new Vector3[pointCount];
            for (int i = 0; i < pointCount; i++)
            {
                Vector3 dir = Random.onUnitSphere;
                float radiusScale = Random.Range(1f - jitter, 1f + jitter); // 凹凸をつける
                points[i] = Vector3.Scale(dir, h) * radiusScale;            // 箱のサイズに合わせて楕円体状に広げる
            }

            return FractureMeshUtility.BuildConvexHullMesh(points);
        }
    }
}
