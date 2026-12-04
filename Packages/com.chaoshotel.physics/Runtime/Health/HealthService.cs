using System.Collections.Generic;
using UnityEngine;
using VContainer.Unity;

namespace ChaosHotel.Physics.Damage
{
    // 体力の自然回復をまとめて行う
    // 全てのHealthを毎フレーム回すと、ホテル中の物が数千個になった時に無駄が大きいので、
    // 「体力が減っていて回復が必要な物」だけを集合で持ち、それだけを回す(満タンになったら外す)
    public class HealthService : ITickable
    {
        readonly HashSet<Health> regenerating = new HashSet<Health>();
        readonly List<Health> buffer = new List<Health>();

        public int RegeneratingCount => regenerating.Count;

        public void Track(Health health)
        {
            if (health.NeedsRegen) regenerating.Add(health);
        }

        public void Untrack(Health health)
        {
            regenerating.Remove(health);
        }

        public void Tick()
        {
            if (regenerating.Count == 0) return;

            // 回復中に集合が変わってもいいように、コピーしてから回す
            buffer.Clear();
            buffer.AddRange(regenerating);

            float now = Time.time;
            float dt = Time.deltaTime;
            foreach (var health in buffer)
            {
                if (health == null || !health.NeedsRegen)
                {
                    regenerating.Remove(health); // 消えた・死んだ・満タンになった
                    continue;
                }
                if (now - health.LastDamageTime < health.regenDelay) continue; // まだダメージを受けたばかり

                health.Heal(health.regenPerSecond * dt);
                if (!health.NeedsRegen) regenerating.Remove(health);
            }
        }
    }
}
