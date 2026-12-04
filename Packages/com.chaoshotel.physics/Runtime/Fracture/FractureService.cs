using System.Collections.Generic;
using UnityEngine;
using VContainer.Unity;

namespace ChaosHotel.Physics.Fracture
{
    // 「割れて」という依頼を受け付けて、1フレームに処理する件数を制限するサービス
    // 構造の連鎖崩壊などで同じフレームに大量に壊れても、数フレームに分散されて処理落ちしないようにする
    // あわせて、シーンに残っている破片の数にも上限を設け、超えたら古い破片から消す
    // MonoBehaviourではない普通のクラス。VContainerがITickableとして毎フレームTick()を呼ぶ
    public class FractureService : ITickable
    {
        public const int MaxBreaksPerFrame = 20;
        public const int MaxDebris = 500; // シーンに残せる破片の数。超えたら古い順に消す

        readonly Queue<Breakable> queue = new Queue<Breakable>();
        readonly Queue<FragmentResources> debris = new Queue<FragmentResources>(); // 生まれた順
        int debrisCount;

        public int DebrisCount => debrisCount;

        public void Request(Breakable target) => queue.Enqueue(target);

        public void Tick()
        {
            int processed = 0;
            while (processed < MaxBreaksPerFrame && queue.Count > 0)
            {
                var target = queue.Dequeue();
                if (target == null) continue; // 順番待ちの間に消えた(別の破壊に巻き込まれた等)
                target.ExecuteBreak();
                processed++;
            }
        }

        public void RegisterDebris(FragmentResources fragment)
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
        public void UnregisterDebris(FragmentResources fragment)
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
