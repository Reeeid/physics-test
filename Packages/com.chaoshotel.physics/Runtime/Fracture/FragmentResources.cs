using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 破片ごとに新しく作ったメッシュ・マテリアルを、破片が消える時に一緒に破棄する
    // (Unityのメッシュやマテリアルは、GameObjectを消しても自動では消えない。放っておくと破片を作るたびにメモリが増え続ける)
    public class FragmentResources : MonoBehaviour
    {
        Mesh visualMesh;
        Mesh[] colliderMeshes; // 欠けて残った塊は、セルごとの当たり判定を複数持つ
        SharedMaterial material;
        FractureService service;

        internal bool countedAsDebris; // FractureServiceの破片数の上限に数えられているか

        public void Init(Mesh visual, Mesh collider, SharedMaterial sharedMaterial) => Init(visual, new[] { collider }, sharedMaterial);

        public void Init(Mesh visual, Mesh[] colliders, SharedMaterial sharedMaterial)
        {
            visualMesh = visual;
            colliderMeshes = colliders;
            material = sharedMaterial;
            material.Retain();
        }

        // 破片数の上限の管理に登録する(サービスが無いシーンでは上限なし)
        public void TrackAsDebris(FractureService fractureService)
        {
            service = fractureService;
            service?.RegisterDebris(this);
        }

        void OnDestroy()
        {
            service?.UnregisterDebris(this);
            if (visualMesh != null) Destroy(visualMesh);
            if (colliderMeshes != null)
                foreach (var mesh in colliderMeshes)
                    if (mesh != null) Destroy(mesh);
            material?.Release();
        }
    }

    // 1回の破壊で作った、全破片で共有するマテリアル。使っている破片が全部消えたら破棄する(参照カウント)
    public class SharedMaterial
    {
        public Material Material { get; }
        int refCount;

        public SharedMaterial(Material material)
        {
            Material = material;
        }

        public void Retain() => refCount++;

        public void Release()
        {
            if (--refCount > 0 || Material == null) return;
            Object.Destroy(Material);
        }
    }
}
