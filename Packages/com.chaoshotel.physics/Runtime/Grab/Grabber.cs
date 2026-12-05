using System.Collections.Generic;
using UnityEngine;            // Transform, Rigidbody, Physics などUnityの基本機能
using ChaosHotel.Physics.Structure;

namespace ChaosHotel.Physics.Grab
{
    // Main Cameraに付ける。クリックした点(つまんだ点)がholdPointに来るように力で保持する
    // 回転は制御せず物理(重力+トルク)に任せるので、つまんだ点を軸にぶら下がって揺れる
    //
    // 暴れないための工夫:
    //   ・引き寄せる力を「質量×加速度」で決める(軽い破片に強すぎる力がかからない)。減衰は振動しない臨界減衰
    //   ・力に上限を付ける(重い物はゆっくり付いてくる。壁に引っかかっても爆発的な力にならない)
    //   ・掴んでいる間はプレイヤーの体と当たらないようにする(体と押し合って暴れるのを防ぐ)
    //   ・掴んでいる間は回転の減速を強める(離したら元に戻す)
    //   ・離れすぎたら自動で手を離す
    //
    // 入力(マウスなど)はこのクラスでは読まない。掴む・放すは TryGrab() / Release() を、狙っているかの判定は UpdateAim() を、
    // 入力のコンポーネント(既定は同じGameObjectの GrabberMouseInput)が呼ぶ。ゲームパッドなど別の入力にも差し替えられるようにするため
    [DisallowMultipleComponent]
    public class Grabber : MonoBehaviour
    {
        // 入力のコンポーネントが付いていない Grabber に、Awake で自動で付ける入力の型(MonoBehaviour)
        // 既定は GrabberMouseInput(Input System がある時だけ、そのアセンブリが起動時に登録する)。null なら何も付けない
        // ゲーム側の入力を既定にしたい時は、シーンの読み込みより前(RuntimeInitializeOnLoadMethod の BeforeSceneLoad など)に入れる
        public static System.Type DefaultInput;

        public float grabDistance = 4f;      // どこまで届くか(掴める最大距離)
        public float holdDistance = 1.5f;    // 掴んだ物をカメラの前方どのくらいの距離で持つか
        [Tooltip("引き寄せの硬さ(1/s²)。質量に関係なく同じ速さで追従する")]
        public float positionSpring = 60f;
        [Tooltip("減衰の割合。1で振動せずに止まる(臨界減衰)、1未満だと少し揺れる")]
        public float dampingRatio = 1f;
        [Tooltip("引き寄せる力の上限(N)。重い物ほどゆっくり付いてくる")]
        public float maxGrabForce = 300f;
        [Tooltip("掴んでいる間の回転の減速。大きいほどクルクル回りにくい")]
        public float heldAngularDamping = 2f;
        [Tooltip("つまんだ点と持ち手がこれ以上離れたら手を離す(m)")]
        public float breakDistance = 2.5f;
        public float maxGrabMass = 20f;      // これより重い物は持てない(掴めない)
        [Tooltip("掴む対象を探すレイが当たるレイヤー。既定は全レイヤー")]
        public LayerMask grabMask = ~0;

        // Crosshairが読んで色を変えるためのフラグ。外からは読めるがここでしか書き換えない
        public bool IsAimingAtGrabbable { get; private set; }
        public bool IsHolding => heldBody != null; // HUD が読む

        Rigidbody heldBody;      // 今掴んでいる物。何も掴んでいなければnull
        Transform holdPoint;     // カメラの前方、物を引き寄せる目標地点(見えないただの空オブジェクト)
        Vector3 grabLocalOffset; // 「つまんだ点」を、その物体のローカル座標で保存しておく箱

        // 掴む前の設定(離した時に戻す)
        float savedAngularDamping;
        float savedMaxAngularVelocity;

        Collider[] playerColliders;                                // プレイヤーの体のコライダー
        readonly List<Collider> heldColliders = new List<Collider>(); // 掴んでいる物のコライダー(当たり判定を切った相手)
        readonly RaycastHit[] hitBuffer = new RaycastHit[16];         // 毎フレームのレイの結果(使い回してGCを出さない)

        void Awake()
        {
            // カメラ以外に付いていると、胴体の向きでレイを飛ばして別の物を同時に掴んでしまう
            if (GetComponent<Camera>() == null)
            {
                Debug.LogWarning($"Grabber は Main Camera に1つだけ付けてください。{name} の Grabber は無効にします", this);
                enabled = false;
                return;
            }

            // 自分の体(カメラの親をたどったルート)のコライダー
            playerColliders = transform.root.GetComponentsInChildren<Collider>();

            // 入力が無いと掴めないので、入力のコンポーネントが無ければ自動で付ける。
            // 入力を Grabber から分ける前に作ったシーン(Main Camera に Grabber だけが付いている)を、
            // シーンを開き直して保存しなくても今まで通り左クリックで掴めるようにするため。
            // 別の入力を使いたい時は、GrabberMouseInput を付けた上で無効(enabled = false)にしておけば、ここでは付け足さない
            // (付けるのは DefaultInput。Input System があれば GrabberMouseInput が起動時に自分を登録する。無ければ何も付けない)
            if (DefaultInput != null && GetComponent(DefaultInput) == null)
                gameObject.AddComponent(DefaultInput);
        }

        void Start()
        {
            // 見えない空のGameObjectを作ってCamera(transform)の子にする
            holdPoint = new GameObject("HoldPoint").transform;
            holdPoint.SetParent(transform);
            // ローカル座標のz = holdDistanceなので「カメラの正面に固定された点」になる
            holdPoint.localPosition = new Vector3(0f, 0f, holdDistance);
        }

        void OnDisable()
        {
            Release();
        }

        // 入力のコンポーネントが毎フレーム、TryGrab / Release より先に呼ぶ
        // 掴んでいた物が消えていれば後片付けし、掴める物を狙っているか(IsAimingAtGrabbable)を判定し直す
        public void UpdateAim()
        {
            // 掴んでいた物が割れて消えた場合
            if (heldBody == null && heldColliders.Count > 0) Release();

            // 既に掴んでいるならtrue、そうでなければ毎フレーム判定し直す
            IsAimingAtGrabbable = heldBody != null || CheckAimingAtGrabbable();
        }

        bool CheckAimingAtGrabbable()
        {
            return RaycastGrabbable(out _, out _);
        }

        // カメラの正面にレイを飛ばして、掴める物に当たったか調べる(自分の体は無視する)
        bool RaycastGrabbable(out Rigidbody body, out Vector3 point)
        {
            body = null;
            point = Vector3.zero;
            // 名前空間 ChaosHotel.Physics の中では Physics が名前空間を指してしまうので、UnityEngine.Physics と書く
            int count = UnityEngine.Physics.RaycastNonAlloc(transform.position, transform.forward, hitBuffer, grabDistance, grabMask, QueryTriggerInteraction.Ignore);
            float nearest = float.MaxValue;
            RaycastHit best = default;
            bool found = false;
            for (int i = 0; i < count; i++)
            {
                var hit = hitBuffer[i];
                if (hit.collider.transform.root == transform.root) continue; // 自分の体
                if (hit.distance < nearest) { nearest = hit.distance; best = hit; found = true; }
            }
            if (!found || !CanGrab(best.collider.attachedRigidbody)) return false;

            body = best.collider.attachedRigidbody;
            point = best.point;
            return true;
        }

        // 掴める条件: ①Rigidbodyがある ②重すぎない ③Grabbableが付いていて物理で動く物
        //            または、引き抜ける建物の部材(StructuralMember。立っている間はKinematicなので別扱い)
        bool CanGrab(Rigidbody body)
        {
            if (body == null || body.mass > maxGrabMass) return false;
            if (body.isKinematic)
            {
                var member = body.GetComponent<StructuralMember>();
                return member != null && member.pullable && !member.IsDetached;
            }
            return body.GetComponent<Grabbable>() != null;
        }

        // 正面の掴める物を掴む。掴めたら true
        // 既に何か掴んでいる時は何もしない(2個目は掴まない)。無効な Grabber も掴まない(入力を分ける前は Update が呼ばれず掴めなかったのと同じ)
        public bool TryGrab()
        {
            if (!isActiveAndEnabled || heldBody != null) return false;
            if (!RaycastGrabbable(out var body, out var point))
                return false;

            // 建物の部材を掴んだら、構造から引き抜く(物理で動くようになり、支えていた物は崩れ始める)
            if (body.isKinematic)
                body.GetComponent<StructuralMember>().Detach();

            heldBody = body; // 以後「掴んでいる」状態になる

            savedAngularDamping = body.angularDamping;
            savedMaxAngularVelocity = body.maxAngularVelocity;
            body.constraints = RigidbodyConstraints.None; // Freeze Rotationが付いてても強制解除
            body.angularDamping = heldAngularDamping;     // 回転が続きすぎないように
            body.maxAngularVelocity = 10f;                // 薄い/不規則な形状は回転慣性が小さく、簡単に高速回転してしまうので上限を設ける

            // 自分の体と当たらないようにする(体と押し合うと、物が暴れたりプレイヤーが押されたりする)
            body.GetComponentsInChildren(heldColliders);
            foreach (var held in heldColliders)
                foreach (var mine in playerColliders)
                    if (held != null && mine != null) UnityEngine.Physics.IgnoreCollision(held, mine, true);

            // レイが当たったワールド座標の点を、物体のローカル座標に変換して保存
            // → 物体が後で動いたり回転しても、「どこを掴んだか」を相対位置でずっと覚えておける
            grabLocalOffset = body.transform.InverseTransformPoint(point);
            return true;
        }

        // 手を離す(何も掴んでいなければ何もしない)
        public void Release()
        {
            // 体との当たり判定を元に戻す(割れて消えたコライダーは飛ばす)
            foreach (var held in heldColliders)
                foreach (var mine in playerColliders)
                    if (held != null && mine != null) UnityEngine.Physics.IgnoreCollision(held, mine, false);
            heldColliders.Clear();

            if (heldBody != null)
            {
                heldBody.angularDamping = savedAngularDamping;
                heldBody.maxAngularVelocity = savedMaxAngularVelocity;
            }
            heldBody = null;
        }

        void FixedUpdate() // 物理演算のタイミングで一定間隔ごとに呼ばれる(Updateとは別)
        {
            if (heldBody == null) return; // 何も持っていなければ何もしない

            // 保存したローカル座標を、今のワールド座標に変換し直す
            // = 「つまんだ点」が今どこにあるか(物体が回転していても正しい位置が出る)
            Vector3 grabWorldPoint = heldBody.transform.TransformPoint(grabLocalOffset);

            // バネの変位: 「持ち手(holdPoint)」と「つまんだ点」のズレのベクトル
            Vector3 posError = holdPoint.position - grabWorldPoint;
            if (posError.magnitude > breakDistance)
            {
                Release(); // 壁の向こうに引っかかった等。無理に引っ張り続けると暴れるので手を離す
                return;
            }

            // ダンパー用: つまんだ点が(回転も含めて)今どれくらいの速度で動いているか
            Vector3 pointVelocity = heldBody.GetPointVelocity(grabWorldPoint);

            // バネ-ダンパーを「加速度」で決めて、質量を掛けて力にする
            // → 軽い破片も重い箱も同じように追従する(力が一定だと、軽い物ほど急加速して暴れる)
            // 減衰 = 2√k × 減衰比。減衰比1(臨界減衰)なら行き過ぎて揺れ戻ることがない
            float damping = 2f * Mathf.Sqrt(positionSpring) * dampingRatio;
            Vector3 accel = posError * positionSpring - pointVelocity * damping;
            Vector3 force = Vector3.ClampMagnitude(accel * heldBody.mass, maxGrabForce); // 重い物は上限で頭打ちになり、ゆっくり付いてくる

            // 重心(Center of Mass)から外れた"つまんだ点"に力をかけるので、
            // Unityの物理エンジンが自動で並進(位置)だけでなくトルク(回転)も計算してくれる
            // → 重力と合わさることで、重心がつまんだ点の真下に来るよう自然に回転して揺れる
            heldBody.AddForceAtPosition(force, grabWorldPoint, ForceMode.Force);
        }
    }
}
