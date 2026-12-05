using System;
using System.Collections.Concurrent;
using System.Threading;
using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 割れる処理の重い組み立て(島分け・凸の塊のまとめ直し・面の張り直し・頂点の配列作り)を受け持つ、専用のスレッド
    //
    // なぜ専用スレッドか:
    //   ・組み立ては普通の C# のクラス・List を使う処理なので、Burst のジョブにするには全部書き直しが要る。スレッドならそのまま動く
    //   ・大きな物を何度も欠けさせると1回で数百msかかることがあり、メインスレッドでは数フレームに分けても固まる
    //   ・Job System のワーカーを長く占有すると、物理や描画のジョブが待たされる。自分専用のスレッドなら影響しない
    // 決まり: ここで動く処理は Unity のオブジェクト(Mesh・Transform など)に触らない。Mesh を作るのは結果を受け取ったメインスレッド
    //
    // スレッドは1本だけ。頼まれた順に1件ずつ処理する(同時に割れた物が多くても、CPU のコアを奪い合わない)
    internal static class FractureWorker
    {
        // 頼んだ仕事1件。IsDone になったら Error を確かめてから結果を使う
        public sealed class Work
        {
            internal Action action;
            volatile bool done;
            public bool IsDone => done;
            public Exception Error { get; private set; }
            public bool Cancelled { get; private set; }

            // 結果がもう要らない(頼んだ物が消えた)。まだ始まっていなければ処理しない
            public void Cancel() => Cancelled = true;

            internal void Run()
            {
                try
                {
                    if (!Cancelled) action();
                }
                catch (Exception e)
                {
                    Error = e;
                }
                finally
                {
                    action = null;
                    done = true;
                }
            }
        }

        static BlockingCollection<Work> queue;
        static Thread thread;
        static readonly object gate = new object();

        // 仕事を頼む。専用スレッドがまだ無ければ作る
        public static Work Run(Action action)
        {
            var work = new Work { action = action };
            lock (gate)
            {
                EnsureThread();
                queue.Add(work);
            }
            return work;
        }

        static void EnsureThread()
        {
            if (thread != null && thread.IsAlive) return;
            queue = new BlockingCollection<Work>();
            var q = queue;
            thread = new Thread(() => Loop(q))
            {
                Name = "ChaosHotel.FractureWorker",
                IsBackground = true, // アプリの終了を妨げない
                Priority = System.Threading.ThreadPriority.BelowNormal, // メインスレッド・描画より後回しでよい
            };
            thread.Start();
            Application.quitting -= Stop;
            Application.quitting += Stop;
            AppDomain.CurrentDomain.DomainUnload -= OnDomainUnload;
            AppDomain.CurrentDomain.DomainUnload += OnDomainUnload; // エディタでスクリプトを読み込み直す時も止める
        }

        static void Loop(BlockingCollection<Work> q)
        {
            // プロファイラにこのスレッドを登録する(登録しないと、ここで動く処理の目印が記録されない)
            UnityEngine.Profiling.Profiler.BeginThreadProfiling("ChaosHotel", "FractureWorker");
            try
            {
                foreach (var work in q.GetConsumingEnumerable()) work.Run();
            }
            catch (ObjectDisposedException) { } // 止めた
            catch (ThreadAbortException) { }    // ドメインのリロードで止められた
            finally
            {
                UnityEngine.Profiling.Profiler.EndThreadProfiling();
            }
        }

        static void OnDomainUnload(object sender, EventArgs e) => Stop();

        // スレッドを止める。待っている仕事は捨てる(頼んだ側はもういない)
        static void Stop()
        {
            lock (gate)
            {
                if (queue == null) return;
                queue.CompleteAdding();
                thread?.Join(1000); // 処理中の1件が終わるのを少しだけ待つ
                queue.Dispose();
                queue = null;
                thread = null;
            }
        }
    }
}
