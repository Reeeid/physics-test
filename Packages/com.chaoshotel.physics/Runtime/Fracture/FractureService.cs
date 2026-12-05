using System.Collections.Generic;
using System.Diagnostics;
using Unity.Profiling;
using Object = UnityEngine.Object;
using VContainer.Unity;

namespace ChaosHotel.Physics.Fracture
{
    // 「割れて」という依頼を受け付けて、重い処理が1フレームに集中しないように少しずつ進めるサービス
    // 構造の連鎖崩壊などで同じフレームに大量に壊れても、数フレームに分散されて処理落ちしないようにする
    //   ・始める: 順番待ちの列から、1フレームに maxBreaksPerFrame 件まで、startBudgetMs ミリ秒の予算内で(ジョブの入力を用意して投げる)
    //   ・進める: 割れる途中の物(Breakable.StepBreak)を、1フレームに stepBudgetMs ミリ秒の予算内で1段階ずつ進める
    //   (値は ChaosPhysicsSettings)
    //            メッシュ作成と入れ替え(GameObject の生成)はメインスレッドでしかできず重いので、ここに予算をかける
    //            (以前は「始める」側にしか上限が無く、同じフレームに終わったジョブの入れ替えが一度に走って処理落ちしていた)
    // あわせて、シーンに残っている破片の数にも上限を設け、超えたら古い破片から消す
    // MonoBehaviourではない普通のクラス。VContainerがITickableとして毎フレームTick()を呼ぶ
    public class FractureService : ITickable
    {
        readonly ChaosPhysicsSettings settings;

        // VContainer は [Inject] の付いたこちらを使う(RegisterChaosPhysics が設定を登録する)
        [VContainer.Inject]
        public FractureService(ChaosPhysicsSettings settings) => this.settings = settings != null ? settings : ChaosPhysicsSettings.Default;
        public FractureService() : this(null) { }

        internal ChaosPhysicsSettings Settings => settings;
        public int MaxDebris => settings.maxDebris; // シーンに残せる破片の数。超えたら古い順に消す

        readonly Queue<Breakable> queue = new Queue<Breakable>();
        readonly List<Breakable> inFlight = new List<Breakable>(); // 割れる途中の物(始めた順)
        readonly Queue<FragmentResources> debris = new Queue<FragmentResources>(); // 生まれた順
        readonly Stopwatch stopwatch = new Stopwatch();
        int debrisCount;

        public int DebrisCount => debrisCount;
        public int QueuedCount => queue.Count;
        public int InFlightCount => inFlight.Count;

        internal void Request(Breakable target) => queue.Enqueue(target);

        // Breakable.BeginBreak が呼ぶ。以降の段階をこのサービスが進める
        internal void TrackInFlight(Breakable target) => inFlight.Add(target);

        // プロファイラで重い所を見分けるための目印(Unity の Profiler に Chaos.～ の名前で出る。計測しない時はほぼ無料)
        static readonly ProfilerMarker StepMarker = new ProfilerMarker("Chaos.Fracture.Step");
        static readonly ProfilerMarker BeginMarker = new ProfilerMarker("Chaos.Fracture.Begin");

        public void Tick()
        {
            // 先に、前のフレームまでに始めた物を進める(ジョブはその間にワーカースレッドで進んでいる)
            using (StepMarker.Auto()) StepInFlight();

            // 始めるのにも時間の予算を設ける。凸の塊の多い物は、ジョブの入力を用意するだけで1件 0.5ms ほどかかり、
            // 爆発で20件が同じフレームに来ると 10ms 止まっていた。予算を使い切ったら残りは次のフレームに回す(最低1件は始める)
            stopwatch.Restart();
            int started = 0;
            while (started < settings.maxBreaksPerFrame && queue.Count > 0)
            {
                if (started > 0 && stopwatch.Elapsed.TotalMilliseconds >= settings.startBudgetMs) break;
                var target = queue.Dequeue();
                if (target == null) continue; // 順番待ちの間に消えた(別の破壊に巻き込まれた等)
                using (BeginMarker.Auto()) target.BeginBreak();
                started++;
            }
        }

        // 始めた順に1段階ずつ進める。予算を使い切ったら、残りは次のフレームに回す
        // ただし重い処理を最低1回はする(予算より重い1段階があっても、止まらずに必ず進むように)
        void StepInFlight()
        {
            stopwatch.Restart();
            bool didWork = false;
            for (int i = 0; i < inFlight.Count;)
            {
                if (didWork && stopwatch.Elapsed.TotalMilliseconds >= settings.stepBudgetMs) break;

                var target = inFlight[i];
                if (target == null) { inFlight.RemoveAt(i); continue; } // 途中で消えた(後片付けは Breakable.OnDestroy が済ませている)

                var result = target.StepBreak();
                if (result != Breakable.StepResult.Waiting) didWork = true;
                if (result == Breakable.StepResult.Finished) inFlight.RemoveAt(i); // 順番を保つため、詰めて消す(件数は少ない)
                else i++;
            }
        }

        internal void RegisterDebris(FragmentResources fragment)
        {
            if (fragment.countedAsDebris) return;
            fragment.countedAsDebris = true;
            debris.Enqueue(fragment);
            debrisCount++;

            // 上限を超えたら、古い破片から消す(再分割などで先に消えた破片は飛ばす)
            while (debrisCount > MaxDebris && debris.Count > 0)
            {
                var oldest = debris.Dequeue();
                if (oldest == null || !oldest.countedAsDebris) continue;
                UnregisterDebris(oldest);
                Object.Destroy(oldest.gameObject);
            }

            // 先に消えた破片の跡がキューにたまりすぎたら掃除する
            if (debris.Count > MaxDebris * 2) Compact();
        }

        // 破片が消えた時に呼ばれる(2回呼ばれても1回分しか数えない)
        internal void UnregisterDebris(FragmentResources fragment)
        {
            if (!fragment.countedAsDebris) return;
            fragment.countedAsDebris = false;
            debrisCount--;
        }

        void Compact()
        {
            int n = debris.Count;
            for (int i = 0; i < n; i++)
            {
                var f = debris.Dequeue();
                if (f != null && f.countedAsDebris) debris.Enqueue(f);
            }
        }
    }
}
