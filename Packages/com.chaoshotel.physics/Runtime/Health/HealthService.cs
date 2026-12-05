using System.Collections.Generic;
using UnityEngine;
using VContainer.Unity;

namespace ChaosHotel.Physics.Damage
{
    // 体力の自然回復と、衝突ダメージの後計算をまとめて行う
    // 全てのHealthを毎フレーム回すと、ホテル中の物が数千個になった時に無駄が大きいので、
    // 「体力が減っていて回復が必要な物」だけを集合で持ち、それだけを回す(満タンになったら外す)
    // 衝突ダメージも「このフレームにぶつかった物」だけを列に積んでもらい、Tick で1回ずつダメージにする(→ ImpactDamage)
    public class HealthService : ITickable
    {
        readonly HashSet<Health> regenerating = new HashSet<Health>();
        readonly List<Health> buffer = new List<Health>();
        readonly List<ImpactDamage> pendingImpacts = new List<ImpactDamage>();
        readonly List<ImpactDamage> impactBuffer = new List<ImpactDamage>();

        public int RegeneratingCount => regenerating.Count;

        internal void Track(Health health)
        {
            if (health.NeedsRegen) regenerating.Add(health);
        }

        internal void Untrack(Health health)
        {
            regenerating.Remove(health);
        }

        // ImpactDamage が、そのフレーム最初の衝突で呼ぶ
        internal void QueueImpact(ImpactDamage impact) => pendingImpacts.Add(impact);

        static readonly Unity.Profiling.ProfilerMarker TickMarker = new Unity.Profiling.ProfilerMarker("Chaos.Health.Tick");

        public void Tick()
        {
            using var _ = TickMarker.Auto();
            ResolveImpacts();
            Regenerate();
        }

        // このフレームにたまった衝突を、物ごとに1回のダメージにする
        // (ダメージで割れた物が新しい破片を作り、その破片がまた積むことがあるので、コピーしてから回す)
        void ResolveImpacts()
        {
            if (pendingImpacts.Count == 0) return;
            impactBuffer.Clear();
            impactBuffer.AddRange(pendingImpacts);
            pendingImpacts.Clear();
            foreach (var impact in impactBuffer)
                if (impact != null) impact.ResolvePending();
        }

        void Regenerate()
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
