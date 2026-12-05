using UnityEngine;
using VContainer;
using ChaosHotel.Physics.Fracture;
using ChaosHotel.Physics.Grab;

namespace ChaosHotel.Physics.Structure
{
    // 建物の部材(柱・梁・壁・床など)に付ける。触れ合っている部材同士が自動で「支えのグラフ」に繋がり、
    // 地面までの支えが無くなったら、少しきしんでから落ちる(落ちた先で物に当たれば、Breakableの体力が減って割れる)
    // 計算はStructureServiceがまとめて行う(仕組みは docs/physics/04_structure_graph.md)
    //
    // 立っている間はKinematic(物理で動かない)にしておき、支えを失った瞬間に普通の物理に切り替える
    // エディタでは メニュー Chaos Hotel > 構造のつながりを表示 で、Playしなくても支えの状態を確認できる
    [DisallowMultipleComponent]
    public class StructuralMember : MonoBehaviour
    {
        [Tooltip("基礎として固定する。他の部材を支える起点になる(地面に触れている部材は自動で起点になる)")]
        public bool isAnchor;
        [Tooltip("プレイヤーが掴んで構造から引き抜けるか")]
        public bool pullable = true;
        public enum CollapseScale
        {
            Small, // 小さく壊れる: 支えが全部消えた時だけ落ちる(柱・間仕切りなど。壊れた所の周りで止まる)
            Large, // 大きく壊れる: 最初にあった支えが1つでも消えたら落ちる(梁・床など。上に載っている物へ連鎖する)
        }

        [Tooltip("小さく: 支えが全部消えた時だけ落ちる / 大きく: 支えが1つでも消えたら落ちる(連鎖する)")]
        public CollapseScale collapse = CollapseScale.Small;
        [Tooltip("Play中、Sceneビューに支えの状態を表示する")]
        public bool showGizmo = true;

        public Bounds WorldBounds { get; private set; } // 登録時の外形(立っている間は動かないので固定)
        public bool IsDetached { get; private set; }
        public bool IsFalling => fallScheduled && !IsDetached; // 支えを失って、落ちるまでのきしみ中

        // 支えを失った(きしみ始めた)時。少し後に Detached が続く。きしむ音・ほこりなどに使う
        public event System.Action<StructuralMember> SupportLost;
        // 構造から外れて落ち始めた時(支えを失った後のきしみが終わった、または Detach が呼ばれた)
        public event System.Action<StructuralMember> Detached;
        // どの部材でも呼ばれる版(全体を見たい側用)
        public static event System.Action<StructuralMember> AnySupportLost;
        public static event System.Action<StructuralMember> AnyDetached;

        // ドメインをリロードしない設定では static が前回の Play から残るので、Play の開始時に空にする
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetStatics()
        {
            AnySupportLost = null;
            AnyDetached = null;
        }

        // StructureService が支えを失ったと判定した時に呼ぶ
        internal void NotifySupportLost()
        {
            Raise(SupportLost);
            Raise(AnySupportLost);
        }

        // 購読者の例外で構造の処理が止まらないようにする
        void Raise(System.Action<StructuralMember> handler)
        {
            try { handler?.Invoke(this); } catch (System.Exception e) { Debug.LogException(e, this); }
        }

        internal StructureGraph.Node node; // StructureServiceが管理する、グラフ上の自分
        internal bool fallScheduled;

        Rigidbody body;
        StructureService service;
        Vector3 restPosition; // きしみで震わせる時の基準位置

        [Inject]
        public void Construct(StructureService structureService)
        {
            service = structureService;
        }

        void Awake()
        {
            body = GetComponent<Rigidbody>();
            if (body == null)
            {
                body = gameObject.AddComponent<Rigidbody>();
                // 重さ = 素材の密度 × 体積(Breakableの破片の重さと同じ考え方なので、壊れても総重量が変わらない)
                var breakable = GetComponent<Breakable>();
                float density = breakable != null ? breakable.Profile.density : 15f;
                var renderer = GetComponent<Renderer>();
                Vector3 size = renderer != null ? renderer.bounds.size : ComputeBounds(gameObject).size;
                body.mass = Mathf.Max(0.1f, density * size.x * size.y * size.z);
            }
            body.isKinematic = true; // 支えを失うまでは動かない
        }

        internal StructureService Service => service ?? ChaosPhysicsServices.Structure;

        // 欠けて残った塊として、元の部材の代わりにすぐグラフへ入れる(Start を待つと、その間に上の部材が支えを失ったと判定される)
        // 当たり判定の外形は追加した直後だとまだ正しくないことがあるので、見た目の外形を使う
        internal void PrepareAsReplacement(StructureService structureService)
        {
            service = structureService;
            restPosition = transform.position;
            var r = GetComponent<Renderer>();
            WorldBounds = r != null ? r.bounds : ComputeBounds(gameObject);
        }

        void Start()
        {
            restPosition = transform.position;
            if (node != null) return; // 欠けて残った塊は PrepareAsReplacement で登録済み
            WorldBounds = ComputeBounds(gameObject);

            // [Inject] で渡されていない時(実行中に Instantiate した物、起動時に非アクティブだった物など)は、共有の参照から拾う
            if (service == null) service = ChaosPhysicsServices.Structure;

            if (service != null) service.Register(this);
            else Debug.LogWarning($"{name}: StructureServiceが見つかりません。シーンに LifetimeScope を置いて builder.RegisterChaosPhysics() を呼んでください", this);
        }

        void OnDestroy()
        {
            // 壊れて破片に入れ替わった時など。グラフから外して、支えていた部材を計算し直させる
            if (service != null) service.Unregister(this);
        }

        // きしみの間、わずかに震わせて落ちそうなことを見せる
        void Update()
        {
            if (!IsFalling) return;
            transform.position = restPosition + Random.insideUnitSphere * 0.004f;
        }

        // 支えを失った: グラフから外れて、普通の物理で落ちる
        public void Detach()
        {
            if (IsDetached) return;
            IsDetached = true;

            if (service != null) service.Unregister(this);
            transform.position = restPosition; // 震えていた分を戻してから落とす
            body.isKinematic = false;
            body.useGravity = true;
            body.WakeUp();
            if (GetComponent<Grabbable>() == null) gameObject.AddComponent<Grabbable>(); // 落ちた部材は残骸として拾える
            Raise(Detached);
            Raise(AnyDetached);
        }

        // 子オブジェクトも含めた、トリガーでないコライダー全体の外形(エディタのつながり表示からも使う)
        public static Bounds ComputeBounds(GameObject go)
        {
            bool any = false;
            var result = new Bounds(go.transform.position, Vector3.zero);
            foreach (var c in go.GetComponentsInChildren<Collider>())
            {
                if (c.isTrigger) continue;
                if (!any) { result = c.bounds; any = true; }
                else result.Encapsulate(c.bounds);
            }
            return result;
        }

        void OnDrawGizmos()
        {
            if (!showGizmo || !Application.isPlaying || node == null) return;
            StructureGizmos.DrawNode(node, IsFalling);
        }
    }

    // Sceneビューへの描画(ゲーム中とエディタのつながり表示で共通)
    internal static class StructureGizmos
    {
        public static readonly Color Anchor = new Color(0.2f, 0.8f, 1f);
        public static readonly Color Supported = new Color(0.3f, 0.9f, 0.3f);      // 小さく壊れる部材
        public static readonly Color SupportedLarge = new Color(0.75f, 0.4f, 1f);  // 大きく壊れる部材(紫)
        public static readonly Color Hanging = new Color(1f, 0.75f, 0.1f);   // 横からの取り付けで支えられている
        public static readonly Color Unsupported = new Color(1f, 0.15f, 0.15f);
        public static readonly Color BearingLine = new Color(0.3f, 0.6f, 1f);
        public static readonly Color LateralLine = new Color(1f, 0.85f, 0.2f);

        public static Color NodeColor(StructureGraph.Node n)
        {
            if (n.ShouldFall) return Unsupported;
            if (n.IsAnchor) return Anchor;
            if (n.lateralHops > 0) return Hanging;
            return n.collapseOnAnyLoss ? SupportedLarge : Supported;
        }

        public static void DrawNode(StructureGraph.Node n, bool falling)
        {
            Gizmos.color = falling ? Unsupported : NodeColor(n);
            Gizmos.DrawWireCube(n.bounds.center, n.bounds.size * 1.01f);
            foreach (var e in n.edges)
            {
                if (e.a != n) continue; // 同じ辺を2回描かない
                Gizmos.color = e.bearing ? BearingLine : LateralLine;
                Gizmos.DrawLine(e.a.bounds.center, e.contactCenter);
                Gizmos.DrawLine(e.contactCenter, e.b.bounds.center);
            }
        }
    }
}
