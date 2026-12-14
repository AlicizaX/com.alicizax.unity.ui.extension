using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using AlicizaX.UI.Runtime;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace AlicizaX.UI.NavigationTests
{
    /// <summary>
    /// PlayMode 版：继承全部确定性用例（此模式下走真实的 Awake/OnEnable），
    /// 再用 <see cref="RecyclerAnimationHarness"/> 搭出的真实 UI 在真实帧上做反复测试与随机操作模糊测试。
    /// </summary>
    public sealed class RecyclerItemAnimationPlayModeTests : RecyclerItemAnimationCases
    {
        private const int AppearRounds = 50;
        private const int FuzzSteps = 500;
        private const int SettleFrameLimit = 900;
        private const int HistoryLength = 20;

        private static readonly HarnessLayout[] AllLayouts =
            { HarnessLayout.Linear, HarnessLayout.Grid, HarnessLayout.Chat, HarnessLayout.Page, HarnessLayout.Circle };

        private static readonly int[] Seeds = { 11, 23, 37, 59, 83 };

        private static readonly MethodInfo LateUpdateMethod =
            typeof(RecyclerView).GetMethod("LateUpdate", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly MethodInfo TickMotionMethod =
            typeof(Scroller).GetMethod("TickMotion", BindingFlags.Instance | BindingFlags.NonPublic);

        private RecyclerAnimationHarness harness;
        private float savedTimeScale;

        [SetUp]
        public void SaveTimeScale()
        {
            savedTimeScale = Time.timeScale;
        }

        [TearDown]
        public void DisposeHarness()
        {
            harness?.Dispose();
            harness = null;
            Time.timeScale = savedTimeScale;
        }

        /// <summary>
        /// 动画按缩放时间推进并整体加速：反复测试关心的是状态机与不变式，不是真实时长。
        /// </summary>
        private void CreateHarness(HarnessLayout layout)
        {
            harness = RecyclerAnimationHarness.Create(layout);
            harness.View.ItemAnimation.UseUnscaledTime = false;
            Time.timeScale = 4f;
        }

        private void AssertFrame(string context)
        {
            string violation = harness.FindFrameViolation();
            Assert.That(violation, Is.Null, context + "：" + violation);
        }

        /// <summary>
        /// 等到动画、滚动全部结束并且连续两帧没有新动画（AfterSettle 的补刷会在落定后那一帧播放挂起的入场）。
        /// </summary>
        private IEnumerator Settle(string context)
        {
            harness.EndDrag();
            int quietFrames = 0;
            for (int frame = 0; frame < SettleFrameLimit; frame++)
            {
                yield return null;
                AssertFrame(context);
                bool quiet = !harness.View.IsItemAnimating && !harness.Scroller.IsMoving && !harness.Scroller.IsDragging;
                quietFrames = quiet ? quietFrames + 1 : 0;
                if (quietFrames >= 2)
                {
                    string violation = harness.FindSettleViolation();
                    Assert.That(violation, Is.Null, context + "（结算后）：" + violation);
                    yield break;
                }
            }

            Assert.Fail(context + "：" + SettleFrameLimit + " 帧内没有结算。");
        }

        // -----------------------------------------------------------------------------------------
        // 反复入场 + 随机打断
        // -----------------------------------------------------------------------------------------

        [UnityTest]
        public IEnumerator RepeatedAppearSurvivesInterrupts([ValueSource(nameof(AllLayouts))] HarnessLayout layout)
        {
            CreateHarness(layout);
            var random = new System.Random(1000 + (int)layout);
            for (int round = 0; round < AppearRounds; round++)
            {
                string context = layout + " round " + round;
                harness.List.SetData(harness.NewData(harness.InitialCount),
                    round % 2 == 0 ? ListScrollPolicy.ResetScroll : ListScrollPolicy.KeepAnchor, ListAppear.Play);
                Assert.That(harness.View.IsItemAnimating, Is.True, context + "：SetData+Play 当帧必须开始入场。");
                AssertFrame(context);

                int waitFrames = random.Next(6);
                for (int i = 0; i < waitFrames; i++)
                {
                    yield return null;
                    AssertFrame(context);
                }

                switch (random.Next(5))
                {
                    case 1:
                        harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.KeepAnchor, ListAppear.Play);
                        break;
                    case 2:
                        harness.SetActive(false);
                        Assert.That(harness.View.IsItemAnimating, Is.False, context + "：隐藏必须让动画到终态。");
                        harness.SetActive(true);
                        break;
                    case 3:
                        harness.List.ScrollToIndex(random.Next(harness.List.DataCount));
                        break;
                    case 4:
                        harness.Scroller.ScrollToDuration((float)random.NextDouble() * harness.Scroller.MaxPosition, 0.3f);
                        break;
                }

                AssertFrame(context + " 打断后");
                yield return Settle(context);
            }

            LogAssert.NoUnexpectedReceived();
        }

        // -----------------------------------------------------------------------------------------
        // 种子随机操作模糊测试
        // -----------------------------------------------------------------------------------------

        [UnityTest]
        public IEnumerator SeededFuzzKeepsInvariants([ValueSource(nameof(AllLayouts))] HarnessLayout layout)
        {
            CreateHarness(layout);
            var history = new Queue<string>(HistoryLength);
            foreach (int seed in Seeds)
            {
                var random = new System.Random(seed);
                history.Clear();
                harness.View.RefreshMode = ListRefreshMode.Immediate;
                harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.ResetScroll, ListAppear.Play);
                for (int step = 0; step < FuzzSteps; step++)
                {
                    if (history.Count == HistoryLength)
                    {
                        history.Dequeue();
                    }

                    history.Enqueue(step + ": " + harness.ApplyRandomOp(random));
                    string violation = harness.FindFrameViolation();
                    if (violation == null)
                    {
                        yield return null;
                        violation = harness.FindFrameViolation();
                    }

                    if (violation != null)
                    {
                        Assert.Fail(layout + " seed " + seed + " step " + step + "：" + violation +
                                    "\n最近操作：\n" + string.Join("\n", history));
                    }
                }

                yield return Settle(layout + " seed " + seed + " 结算");
            }

            LogAssert.NoUnexpectedReceived();
        }

        // -----------------------------------------------------------------------------------------
        // 性能的确定性断言
        // -----------------------------------------------------------------------------------------

        [UnityTest]
        public IEnumerator FrameWorkWhileAnimatingIsAllocationFree([Values(HarnessLayout.Linear, HarnessLayout.Grid)] HarnessLayout layout)
        {
            CreateHarness(layout);
            harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.ResetScroll, ListAppear.Play);
            yield return Settle(layout + " 预热");

            var lateUpdate = (Action)Delegate.CreateDelegate(typeof(Action), harness.View, LateUpdateMethod);
            var tickScroller = (Action<float>)Delegate.CreateDelegate(typeof(Action<float>), harness.Scroller, TickMotionMethod);

            // 真实的每帧工作：滚动器推进（触发布局与滚动进入批次）+ RecyclerView.LateUpdate（flush + 动画推进）。
            void ScrollFrames(float target)
            {
                harness.Scroller.ScrollToDuration(target, 0.5f);
                for (int frame = 0; frame < 40; frame++)
                {
                    tickScroller(0.0125f);
                    lateUpdate();
                }
            }

            // 预热：来回滚动一遍，让池与 uGUI 的注册表都达到稳态容量。
            ScrollFrames(600f);
            ScrollFrames(0f);
            harness.List.PlayAppear();
            lateUpdate();

            Assert.That(() =>
            {
                harness.List.PlayAppear();
                ScrollFrames(600f);
                ScrollFrames(0f);
            }, Is.Not.AllocatingGCMemory(), layout + "：动画 + 滚动进入的每帧工作不允许分配。");

            yield return Settle(layout + " 结束");
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator AnimationsNeverMissOrDestroyPooledInstances([Values(HarnessLayout.Linear, HarnessLayout.Grid)] HarnessLayout layout)
        {
            CreateHarness(layout);
            harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.ResetScroll, ListAppear.Play);
            harness.Scroller.ScrollToDuration(400f, 0.2f);
            yield return Settle(layout + " 预热");
            harness.Scroller.ScrollToDuration(0f, 0.2f);
            yield return Settle(layout + " 预热");

            ViewHolderPool pool = harness.Pool;
            int misses = pool.MissCount;
            int destroys = pool.DestroyCount;
            var random = new System.Random(7);
            for (int round = 0; round < 20; round++)
            {
                harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.ResetScroll, ListAppear.Play);
                harness.Scroller.ScrollToDuration((float)random.NextDouble() * 400f, 0.25f);
                yield return Settle(layout + " round " + round);

                // 可见区内的插入（带插入动画）与删除：数量变化会重新预热，网格走整段重建，都不能让实例抖动。
                harness.List.TryGetVisibleRange(out int start, out _);
                harness.List.Insert(start + 1, harness.NewItem());
                yield return null;
                harness.List.RemoveAt(start + 2);
                yield return Settle(layout + " round " + round + " 增删");
            }

            Assert.That(pool.MissCount, Is.EqualTo(misses), layout + "：预热后动画过程不允许实例化新项。");
            Assert.That(pool.DestroyCount, Is.EqualTo(destroys), layout + "：预热后动画过程不允许销毁实例。");
            LogAssert.NoUnexpectedReceived();
        }

        [UnityTest]
        public IEnumerator IdleFramesAfterSettleDoNotTouchTransforms([ValueSource(nameof(AllLayouts))] HarnessLayout layout)
        {
            CreateHarness(layout);
            harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.ResetScroll, ListAppear.Play);
            yield return Settle(layout + " 入场");

            foreach (Transform child in harness.Content)
            {
                child.hasChanged = false;
            }

            for (int frame = 0; frame < 5; frame++)
            {
                yield return null;
            }

            foreach (Transform child in harness.Content)
            {
                Assert.That(child.hasChanged, Is.False, layout + "：" + child.name + " 在闲置帧被写入。");
            }

            LogAssert.NoUnexpectedReceived();
        }

        /// <summary>
        /// 60 个项同时动画时的 Tick 耗时。编辑器计时噪声大，只报告（写进通过消息）不断言；GC 由上面的用例硬断言。
        /// </summary>
        [Test]
        public void ReportTickCostWithSixtyAnimatingItems()
        {
            var grid = new GridLayoutManager();
            RecyclerViewFixture.SetField(grid, "cellCount", 6);
            using var target = new RecyclerViewFixture(new Vector2(600f, 400f), grid);
            target.CreateTemplate<AnimItem>(new Vector2(100f, 40f)).gameObject.AddComponent<CanvasGroup>();
            target.AddScroller<Scroller>();
            RecyclerView view = target.View;
            view.ItemAnimation.Enabled = true;
            view.ItemAnimation.Appear = new ItemTransition
            {
                Duration = 1000f, Ease = UITransitionEase.OutCubic, Offset = new Vector2(-80f, 0f), Fade = 1f, ScaleDelta = -0.1f
            };
            target.Bind(new Adapter<AnimData>(view)).SetList(BuildSampleData(120));
            view.PlayAppear();
            Assert.That(view.ViewProvider.VisibleCount, Is.GreaterThanOrEqualTo(60), "前置条件：至少 60 个项同时动画。");

            const int ticks = 2000;
            // 测试探针每帧往 List 记进度：先备足容量，计到的就只有引擎本身。
            foreach (AnimItem item in target.Content.GetComponentsInChildren<AnimItem>(true))
            {
                item.Progress.Capacity = ticks + 8;
                item.Progress.Clear();
            }

            double now = 0d;
            view.TickItemAnimations(now);
            var stopwatch = Stopwatch.StartNew();
            for (int i = 0; i < ticks; i++)
            {
                now += 0.016d;
                view.TickItemAnimations(now);
            }

            stopwatch.Stop();
            Assert.That(view.IsItemAnimating, Is.True);
            // 结果写进通过消息：测试报告里直接可见，不往 Console 打日志。
            Assert.Pass("ItemAnimator.Tick：" + view.ViewProvider.VisibleCount + " 项同时动画，平均 " +
                                  (stopwatch.Elapsed.TotalMilliseconds * 1000d / ticks).ToString("F2") + " µs/帧。");
        }

        private static List<AnimData> BuildSampleData(int count)
        {
            var data = new List<AnimData>(count);
            for (int i = 0; i < count; i++)
            {
                data.Add(new AnimData());
            }

            return data;
        }
    }
}
