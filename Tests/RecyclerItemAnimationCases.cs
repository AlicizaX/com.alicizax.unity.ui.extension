using System;
using System.Collections.Generic;
using System.Reflection;
using AlicizaX.UI.Runtime;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.TestTools.Constraints;
using Is = UnityEngine.TestTools.Constraints.Is;

namespace AlicizaX.UI.NavigationTests
{
    public sealed class AnimData : ISimpleViewData
    {
    }

    public sealed class AnimItem : ViewHolder<AnimData>
    {
        public readonly List<float> Progress = new();
        public ItemAnimationKind LastKind;

        /// <summary>
        /// 绑定时抛异常：验证结构事务在业务回调出错时不泄漏实例。
        /// </summary>
        public bool ThrowOnBind;

        protected override void OnBind(AnimData data, int index)
        {
            if (ThrowOnBind)
            {
                throw new InvalidOperationException("bind failed");
            }
        }

        protected override void OnItemAnimation(ItemAnimationKind kind, float progress)
        {
            LastKind = kind;
            Progress.Add(progress);
        }
    }

    /// <summary>
    /// 列表项动画：表现层合成、入场类动画（P1）与结构动画（P2：事务 + scrap + FLIP 补位 + 幽灵项）。
    /// 时间一律经 TickItemAnimations 注入，结果确定。
    /// </summary>
    public abstract class RecyclerItemAnimationCases
    {
        private const float ItemHeight = 40f;
        private const double T0 = 100d;

        private static readonly FieldInfo PoolField =
            typeof(ViewProvider).GetField("pool", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo AnimatorField =
            typeof(RecyclerView).GetField("itemAnimator", BindingFlags.Instance | BindingFlags.NonPublic);

        private RecyclerViewFixture fixture;
        private Scroller scroller;

        [TearDown]
        public void TearDown()
        {
            fixture?.Dispose();
            fixture = null;
            scroller = null;
        }

        // -----------------------------------------------------------------------------------------
        // 搭建
        // -----------------------------------------------------------------------------------------

        private RecyclerView View => fixture.View;

        private ItemAnimationSettings Settings => fixture.View.ItemAnimation;

        private AnimItem CreateFixture(LayoutManager layoutManager, Vector2 viewport, Vector2 itemSize, bool canvasGroup = true)
        {
            fixture = new RecyclerViewFixture(viewport, layoutManager);
            AnimItem template = fixture.CreateTemplate<AnimItem>(itemSize);
            if (canvasGroup)
            {
                template.gameObject.AddComponent<CanvasGroup>();
            }

            scroller = fixture.AddScroller<Scroller>();
            RecyclerViewFixture.CallPrivate(View, "ConfigureScroller");

            // 线性缓动 + 1 秒时长：进度 = 经过时间，断言可以直接按秒推算。
            ItemAnimationSettings settings = View.ItemAnimation;
            settings.Enabled = true;
            settings.Appear = new ItemTransition
            {
                Duration = 1f,
                Ease = UITransitionEase.Linear,
                Offset = new Vector2(-80f, 0f),
                Fade = 1f
            };
            settings.Stagger = default;
            settings.Triggers = ItemAnimationTriggers.None;
            return template;
        }

        private Adapter<AnimData> BindLinear(int count, Vector2? viewport = null)
        {
            CreateFixture(new LinearLayoutManager(), viewport ?? new Vector2(200f, 400f), new Vector2(200f, ItemHeight));
            return BindData(count);
        }

        private Adapter<AnimData> BindData(int count)
        {
            Adapter<AnimData> adapter = fixture.Bind(new Adapter<AnimData>(View));
            adapter.SetList(BuildData(count));
            return adapter;
        }

        private static List<AnimData> BuildData(int count)
        {
            var data = new List<AnimData>(count);
            for (int i = 0; i < count; i++)
            {
                data.Add(new AnimData());
            }

            return data;
        }

        private List<AnimItem> Visible()
        {
            var result = new List<AnimItem>();
            ViewProvider provider = View.ViewProvider;
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                result.Add((AnimItem)provider.GetVisibleViewHolder(i));
            }

            result.Sort((a, b) => a.Index.CompareTo(b.Index));
            return result;
        }

        private AnimItem VisibleAt(int dataIndex)
        {
            return (AnimItem)View.ViewProvider.FindByDataIndex(dataIndex);
        }

        private ViewHolderPool Pool => (ViewHolderPool)PoolField.GetValue(View.ViewProvider);

        /// <summary>
        /// 首帧 Tick 开表（懒启动），返回开表时间。
        /// </summary>
        private double StartClock()
        {
            View.TickItemAnimations(T0);
            return T0;
        }

        private static float OffsetX(ViewHolder holder)
        {
            return holder.RectTransform.anchoredPosition3D.x - holder.LayoutPosition.x;
        }

        private static float Alpha(ViewHolder holder)
        {
            return holder.GetComponent<CanvasGroup>().alpha;
        }

        private static void AssertComposed(ViewHolder holder, string message)
        {
            MotionState motion = holder.Motion;
            Vector3 expected = holder.LayoutPosition + (Vector3)motion.Offset;
            Assert.That(Vector3.Distance(holder.RectTransform.anchoredPosition3D, expected), Is.LessThan(0.001f),
                message + "：anchoredPosition3D 必须等于 LayoutPosition + Motion.Offset。");
            Assert.That(holder.RectTransform.localScale.x, Is.EqualTo(holder.EffectScale * motion.Scale).Within(1e-5f),
                message + "：localScale 必须等于 EffectScale × Motion.Scale。");
        }

        private static void AssertAtRest(ViewHolder holder, string message)
        {
            Assert.That(holder.Motion.Offset, Is.EqualTo(Vector2.zero), message + "：运动偏移未归零。");
            Assert.That(holder.RectTransform.anchoredPosition3D, Is.EqualTo(holder.LayoutPosition), message + "：位置不是布局位置。");
            Assert.That(holder.RectTransform.localScale.x, Is.EqualTo(holder.EffectScale).Within(1e-6f), message + "：缩放不是效果缩放。");
            Assert.That(holder.RectTransform.localRotation, Is.EqualTo(Quaternion.identity), message + "：旋转未归零。");
            CanvasGroup group = holder.GetComponent<CanvasGroup>();
            if (group != null)
            {
                Assert.That(group.alpha, Is.EqualTo(1f), message + "：透明度未回到 1。");
            }
        }

        // -----------------------------------------------------------------------------------------
        // 零值与起点态
        // -----------------------------------------------------------------------------------------

        [Test]
        public void DefaultTransitionIsIdentityAndInstant()
        {
            Assert.That(MotionState.Diff(default(ItemTransition).Endpoint, MotionState.Identity), Is.EqualTo(MotionChannels.None),
                "default(ItemTransition) 必须是恒等：零值不能把项缩成 0 或变透明。");

            BindLinear(20);
            Settings.Appear = default;
            View.PlayAppear();

            Assert.That(View.IsItemAnimating, Is.False, "零时长零延迟的过渡是瞬时的，不应产生运动。");
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
            }
        }

        [Test]
        public void AppearAppliesStartStateOnTheSameFrame()
        {
            BindLinear(20);
            Settings.Stagger = new ItemStagger { LineInterval = 0.1f };
            View.PlayAppear();

            Assert.That(View.IsItemAnimating, Is.True);
            foreach (AnimItem item in Visible())
            {
                // 延迟中的项同样处于起点态（fill-mode: backwards），不会先完整露出一帧。
                Assert.That(OffsetX(item), Is.EqualTo(-80f).Within(1e-4f), "item " + item.DataIndex + " 未当帧写入起点偏移。");
                Assert.That(Alpha(item), Is.EqualTo(0f), "item " + item.DataIndex + " 未当帧写入起点透明度。");
                AssertComposed(item, "item " + item.DataIndex);
                Assert.That(item.Progress, Is.EqualTo(new[] { 0f }), "调度当帧必须以进度 0 通知一次。");
            }
        }

        [Test]
        public void AppearSettlesToRestExactlyAndRaisesCompletedOnce()
        {
            BindLinear(20);
            Settings.Stagger = new ItemStagger { LineInterval = 0.05f };
            int completed = 0;
            View.OnItemAnimationsCompleted += () => completed++;
            View.PlayAppear();

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);
            Assert.That(completed, Is.Zero);
            View.TickItemAnimations(start + 10d);
            View.TickItemAnimations(start + 11d);

            Assert.That(View.IsItemAnimating, Is.False);
            Assert.That(completed, Is.EqualTo(1), "全部结束只通知一次。");
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
                Assert.That(item.Progress[item.Progress.Count - 1], Is.EqualTo(1f), "结束时必须以进度 1 通知。");
            }
        }

        [Test]
        public void ClockStartsOnTheFirstTickAfterScheduling()
        {
            BindLinear(20);
            View.PlayAppear();

            // 调度后很久才第一次推进（例如界面 inactive 期间 SetData）：动画从这一帧才起算。
            View.TickItemAnimations(T0 + 1000d);
            Assert.That(OffsetX(VisibleAt(0)), Is.EqualTo(-80f).Within(1e-4f), "懒启动：首帧必须仍是起点态。");

            View.TickItemAnimations(T0 + 1000.5d);
            Assert.That(OffsetX(VisibleAt(0)), Is.EqualTo(-40f).Within(1e-3f));
        }

        // -----------------------------------------------------------------------------------------
        // 错峰
        // -----------------------------------------------------------------------------------------

        [Test]
        public void LinearStaggerDelaysFollowLineInterval()
        {
            BindLinear(20);
            Settings.Stagger = new ItemStagger { LineInterval = 0.1f };
            View.PlayAppear();

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);

            List<AnimItem> items = Visible();
            Assert.That(items.Count, Is.GreaterThanOrEqualTo(10));
            for (int i = 0; i < items.Count; i++)
            {
                float progress = Mathf.Clamp01(0.5f - 0.1f * i);
                Assert.That(OffsetX(items[i]), Is.EqualTo(-80f * (1f - progress)).Within(1e-3f), "line " + i);
            }
        }

        [Test]
        public void GridStaggerUsesLineAndCrossIntervals()
        {
            var grid = new GridLayoutManager();
            RecyclerViewFixture.SetField(grid, "cellCount", 3);
            CreateFixture(grid, new Vector2(300f, 400f), new Vector2(100f, ItemHeight));
            BindData(30);
            Settings.Stagger = new ItemStagger { LineInterval = 0.3f, CrossInterval = 0.1f };
            View.PlayAppear();

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);

            for (int index = 0; index < 6; index++)
            {
                int line = index / 3;
                int col = index % 3;
                float progress = Mathf.Clamp01(0.5f - (0.3f * line + 0.1f * col));
                Assert.That(OffsetX(VisibleAt(index)), Is.EqualTo(-80f * (1f - progress)).Within(1e-3f),
                    "cell (" + line + "," + col + ")");
            }
        }

        [Test]
        public void ReverseOrderStartsFromTheLastLine()
        {
            BindLinear(5, new Vector2(200f, 200f));
            Settings.Stagger = new ItemStagger { LineInterval = 0.1f, Order = StaggerOrder.Reverse };
            View.PlayAppear();

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);

            List<AnimItem> items = Visible();
            Assert.That(items.Count, Is.EqualTo(5));
            for (int i = 0; i < items.Count; i++)
            {
                float progress = Mathf.Clamp01(0.5f - 0.1f * (4 - i));
                Assert.That(OffsetX(items[i]), Is.EqualTo(-80f * (1f - progress)).Within(1e-3f), "line " + i);
            }
        }

        [Test]
        public void CenterOutOrderRadiatesFromTheMiddleLine()
        {
            BindLinear(5, new Vector2(200f, 200f));
            Settings.Stagger = new ItemStagger { LineInterval = 0.1f, Order = StaggerOrder.CenterOut };
            View.PlayAppear();

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);

            List<AnimItem> items = Visible();
            for (int i = 0; i < items.Count; i++)
            {
                float progress = Mathf.Clamp01(0.5f - 0.1f * Mathf.Abs(i - 2));
                Assert.That(OffsetX(items[i]), Is.EqualTo(-80f * (1f - progress)).Within(1e-3f), "line " + i);
            }
        }

        [Test]
        public void MaxSpreadCompressesTheWholeBatchProportionally()
        {
            BindLinear(20);
            Settings.Stagger = new ItemStagger { StartDelay = 0.2f, LineInterval = 0.1f, MaxSpread = 0.45f };
            View.PlayAppear();

            // 原始跨度 0.1·(n−1) 秒等比压到 0.45 秒：第 i 行延迟 = 0.2 + step·i。
            double start = StartClock();
            View.TickItemAnimations(start + 0.9d);

            List<AnimItem> items = Visible();
            float step = 0.45f / (items.Count - 1);
            Assert.That(0.1f * (items.Count - 1), Is.GreaterThan(0.45f), "前置条件：原始跨度必须超过 MaxSpread。");
            Assert.That(OffsetX(items[items.Count - 1]), Is.EqualTo(-80f * (1f - (0.9f - 0.65f))).Within(1e-3f), "最后一行的延迟必须正好是 StartDelay + MaxSpread。");
            for (int i = 0; i < items.Count; i++)
            {
                float progress = Mathf.Clamp01(0.9f - (0.2f + step * i));
                Assert.That(OffsetX(items[i]), Is.EqualTo(-80f * (1f - progress)).Within(1e-3f), "line " + i);
            }
        }

        [Test]
        public void JitterIsDeterministicAndBounded()
        {
            BindLinear(20);
            Settings.Stagger = new ItemStagger { Jitter = 0.3f };

            float[] first = SampleOffsetsAt(0.2d);
            float[] second = SampleOffsetsAt(0.2d);

            Assert.That(second, Is.EqualTo(first), "抖动按数据索引确定性取值，重播必须一致。");
            bool anyDelayed = false;
            for (int i = 0; i < first.Length; i++)
            {
                // 进度 ≥ 0.2 − 0.3：抖动不超过上限。
                Assert.That(first[i], Is.GreaterThanOrEqualTo(-80f).And.LessThanOrEqualTo(-80f * (1f - 0.2f) + 1e-3f), "item " + i);
                anyDelayed |= first[i] < -80f * (1f - 0.2f) - 1e-3f;
            }

            Assert.That(anyDelayed, Is.True, "Jitter > 0 时至少应有项被推迟。");
        }

        private float[] SampleOffsetsAt(double elapsed)
        {
            View.PlayAppear();
            double start = StartClock();
            View.TickItemAnimations(start + elapsed);
            List<AnimItem> items = Visible();
            var offsets = new float[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                offsets[i] = OffsetX(items[i]);
            }

            View.CompleteItemAnimations();
            return offsets;
        }

        // -----------------------------------------------------------------------------------------
        // 与布局、滚动、回收的合成
        // -----------------------------------------------------------------------------------------

        [Test]
        public void ScrollingDuringAnimationComposesMotionWithLayout()
        {
            BindLinear(60);
            View.PlayAppear();
            double start = StartClock();
            View.TickItemAnimations(start + 0.3d);

            scroller.ScrollTo(100f);
            View.TickItemAnimations(start + 0.4d);

            foreach (AnimItem item in Visible())
            {
                AssertComposed(item, "item " + item.DataIndex);
            }

            Assert.That(OffsetX(VisibleAt(5)), Is.EqualTo(-80f * 0.6f).Within(1e-3f), "滚动不能打断仍在视口内的项的动画。");
        }

        [Test]
        public void RecycledHoldersAreCleanAndNeverDrivenByStaleMotion()
        {
            BindLinear(200);
            View.PlayAppear();
            double start = StartClock();
            View.TickItemAnimations(start + 0.3d);

            // 跳转（非滚动运动）：旧项全部回收或改绑，不算"滚动进入"。
            scroller.ScrollTo(2000f);
            Assert.That(View.IsItemAnimating, Is.False, "回收/改绑必须结束旧数据的动画。");
            View.TickItemAnimations(start + 0.6d);

            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
            }

            foreach (Transform child in fixture.Content)
            {
                var holder = child.GetComponent<AnimItem>();
                if (holder == null || child.gameObject.activeSelf)
                {
                    continue;
                }

                Assert.That(holder.MotionSlot, Is.EqualTo(-1), "池内实例不能还挂着运动。");
                Assert.That(holder.RectTransform.localScale, Is.EqualTo(Vector3.one));
                Assert.That(holder.GetComponent<CanvasGroup>().alpha, Is.EqualTo(1f), "池内实例透明度必须复位。");
            }
        }

        [Test]
        public void RelayoutDuringAnimationKeepsTheAnchor()
        {
            // 变长列表改高时按首条可见项的布局顶边做锚点补偿；运动偏移不能参与这次计算。
            fixture = new RecyclerViewFixture(new Vector2(200f, 400f), new LinearLayoutManager { VariableItemLength = true });
            fixture.CreateTemplate<DeclaredLengthItem>(new Vector2(200f, ItemHeight));
            scroller = fixture.AddScroller<Scroller>();
            RecyclerViewFixture.CallPrivate(View, "ConfigureScroller");
            Settings.Enabled = true;
            Settings.Appear = new ItemTransition { Duration = 1f, Offset = new Vector2(0f, 300f) };
            Adapter<DeclaredLengthData> adapter = fixture.Bind(new Adapter<DeclaredLengthData>(View));
            var data = new List<DeclaredLengthData>();
            for (int i = 0; i < 40; i++)
            {
                data.Add(new DeclaredLengthData { Length = 56f });
            }

            adapter.SetList(data);
            View.ScrollToIndex(20);
            View.PlayAppear();
            double start = StartClock();
            View.TickItemAnimations(start + 0.2d);

            ViewHolder anchor = View.ViewProvider.FindFirstVisible();
            int anchorData = anchor.DataIndex;
            float before = anchor.LayoutPosition.y;
            Assert.That(anchor.Motion.Offset.y, Is.GreaterThan(100f), "前置条件：锚点项正处于运动中。");

            data[0].Length += 40f;
            adapter.NotifyItemChanged(0, true);

            Assert.That(View.TryGetViewHolder(anchorData, out ViewHolder after), Is.True);
            Assert.That(after.LayoutPosition.y, Is.EqualTo(before).Within(0.5f), "动画中改高导致视口内容跳动。");
            ViewProvider provider = View.ViewProvider;
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                AssertComposed(provider.GetVisibleViewHolder(i), "relayout item " + provider.GetVisibleViewHolder(i).DataIndex);
            }
        }

        [Test]
        public void PageScrollEffectComposesWithMotionScale()
        {
            var page = new PageLayoutManager();
            CreateFixture(page, new Vector2(300f, 200f), new Vector2(300f, 200f));
            View.Direction = Direction.Horizontal;
            BindData(8);
            scroller.ScrollTo(120f);
            Settings.Appear = new ItemTransition { Duration = 1f, ScaleDelta = -0.5f };
            View.PlayAppear();

            foreach (AnimItem item in Visible())
            {
                Assert.That(item.Motion.Scale, Is.EqualTo(0.5f));
                AssertComposed(item, "page item " + item.DataIndex);
            }

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);
            foreach (AnimItem item in Visible())
            {
                AssertComposed(item, "page item " + item.DataIndex);
            }

            View.TickItemAnimations(start + 5d);
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "page item " + item.DataIndex);
            }
        }

        [Test]
        public void CircleScrollEffectComposesWithMotionScale()
        {
            CreateFixture(new CircleLayoutManager(), new Vector2(240f, 240f), new Vector2(40f, 40f));
            BindData(10);
            Settings.Appear = new ItemTransition { Duration = 1f, ScaleDelta = 0.25f, Rotation = 30f };
            View.PlayAppear();

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);
            foreach (AnimItem item in Visible())
            {
                AssertComposed(item, "circle item " + item.DataIndex);
                Assert.That(item.RectTransform.localEulerAngles.z, Is.EqualTo(15f).Within(1e-3f));
            }

            View.TickItemAnimations(start + 5d);
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "circle item " + item.DataIndex);
            }
        }

        // -----------------------------------------------------------------------------------------
        // 触发时机
        // -----------------------------------------------------------------------------------------

        [Test]
        public void AfterSettleDefersAppearUntilTheRebuildFlush()
        {
            Adapter<AnimData> adapter = BindLinear(60);
            View.RefreshMode = ListRefreshMode.AfterSettle;
            scroller.ScrollToDuration(200f, 1f);
            Assert.That(scroller.IsMoving, Is.True, "前置条件：滚动器必须处于运动状态。");

            adapter.NotifyDataChanged();
            View.PlayAppear();
            Assert.That(View.IsItemAnimating, Is.False, "重建被推迟时入场也必须推迟。");

            scroller.StopMovement(ScrollStopReason.Completed);

            Assert.That(View.IsItemAnimating, Is.True, "落定后的那次重建必须播放挂起的入场。");
            foreach (AnimItem item in Visible())
            {
                Assert.That(OffsetX(item), Is.EqualTo(-80f).Within(1e-4f), "item " + item.DataIndex);
            }
        }

        [Test]
        public void ResetDropsAPendingAppear()
        {
            Adapter<AnimData> adapter = BindLinear(60);
            View.RefreshMode = ListRefreshMode.AfterSettle;
            scroller.ScrollToDuration(200f, 1f);
            adapter.NotifyDataChanged();
            View.PlayAppear();

            adapter.SetList(BuildData(30));
            scroller.StopMovement(ScrollStopReason.Completed);

            Assert.That(View.IsItemAnimating, Is.False, "SetList（不带 Play）必须作废之前挂起的入场请求。");
        }

        [Test]
        public void SetDataWithPlayAppliesTheStartStateImmediately()
        {
            fixture = new RecyclerViewFixture(new Vector2(200f, 400f), new LinearLayoutManager());
            AnimItem template = fixture.CreateTemplate<AnimItem>(new Vector2(200f, ItemHeight));
            template.gameObject.AddComponent<CanvasGroup>();
            RecyclerViewFixture.SetField(View, "templates", new ViewHolder[] { template });
            fixture.Root.SetActive(true);
            Settings.Enabled = true;
            Settings.Appear = new ItemTransition { Duration = 1f, Offset = new Vector2(-80f, 0f), Fade = 1f };

            var list = new UGList<AnimData>(View);
            list.SetData(BuildData(20), ListScrollPolicy.ResetScroll, ListAppear.Play);

            Assert.That(list.IsItemAnimating, Is.True);
            foreach (AnimItem item in Visible())
            {
                Assert.That(OffsetX(item), Is.EqualTo(-80f).Within(1e-4f), "item " + item.DataIndex);
            }

            list.SetData(BuildData(20));
            Assert.That(list.IsItemAnimating, Is.False, "不带 Play 的 SetData 是刷新，不能播放入场。");
        }

        [Test]
        public void InsertAnimatesOnlyTheInsertedItems()
        {
            Adapter<AnimData> adapter = BindLinear(5);
            Settings.Triggers = ItemAnimationTriggers.Insert;

            adapter.Insert(2, new AnimData());

            foreach (AnimItem item in Visible())
            {
                if (item.DataIndex == 2)
                {
                    Assert.That(OffsetX(item), Is.EqualTo(-80f).Within(1e-4f), "插入项必须入场。");
                    Assert.That(item.LastKind, Is.EqualTo(ItemAnimationKind.Insert));
                }
                else
                {
                    AssertAtRest(item, "未插入的项 " + item.DataIndex);
                }
            }
        }

        [Test]
        public void InsertWithoutTheTriggerDoesNotAnimate()
        {
            Adapter<AnimData> adapter = BindLinear(5);
            adapter.Insert(2, new AnimData());
            Assert.That(View.IsItemAnimating, Is.False);
        }

        [Test]
        public void DeferredInsertsMergeAndPlayAtTheFlush()
        {
            // 数据要超过一屏，滚动器才能进入运动状态。
            Adapter<AnimData> adapter = BindLinear(20);
            Settings.Triggers = ItemAnimationTriggers.Insert;
            View.RefreshMode = ListRefreshMode.AfterSettle;
            scroller.ScrollToDuration(1f, 1f);
            Assert.That(scroller.IsMoving, Is.True);

            adapter.Insert(1, new AnimData());
            adapter.Insert(2, new AnimData());
            Assert.That(View.IsItemAnimating, Is.False);

            scroller.StopMovement(ScrollStopReason.Completed);

            foreach (AnimItem item in Visible())
            {
                if (item.DataIndex == 1 || item.DataIndex == 2)
                {
                    Assert.That(OffsetX(item), Is.EqualTo(-80f).Within(1e-4f), "插入项 " + item.DataIndex);
                }
                else
                {
                    AssertAtRest(item, "未插入的项 " + item.DataIndex);
                }
            }
        }

        [Test]
        public void ScrollInAnimatesOnlyNewlyRevealedItems()
        {
            BindLinear(60);
            Settings.Triggers = ItemAnimationTriggers.ScrollIn;
            var before = new HashSet<int>();
            foreach (AnimItem item in Visible())
            {
                before.Add(item.DataIndex);
            }

            scroller.ScrollToDuration(120f, 1f);
            RecyclerViewFixture.CallPrivate(scroller, "TickMotion", 0.5f);
            Assert.That(scroller.IsMoving, Is.True, "前置条件：仍处于滚动运动中。");

            int revealed = 0;
            foreach (AnimItem item in Visible())
            {
                if (before.Contains(item.DataIndex))
                {
                    AssertAtRest(item, "原本可见的项 " + item.DataIndex);
                    continue;
                }

                revealed++;
                Assert.That(OffsetX(item), Is.EqualTo(-80f).Within(1e-4f), "滚动带进视口的项 " + item.DataIndex);
                Assert.That(item.LastKind, Is.EqualTo(ItemAnimationKind.ScrollIn));
            }

            Assert.That(revealed, Is.GreaterThan(0), "前置条件：滚动必须带进新项。");
        }

        [Test]
        public void JumpScrollDoesNotCountAsScrollIn()
        {
            BindLinear(60);
            Settings.Triggers = ItemAnimationTriggers.ScrollIn;
            scroller.ScrollTo(800f);
            Assert.That(View.IsItemAnimating, Is.False, "跳转不是滚动运动，带出的项不播放。");
        }

        // -----------------------------------------------------------------------------------------
        // 生命周期、模板覆盖与回调
        // -----------------------------------------------------------------------------------------

        [Test]
        public void DisableCompletesEveryAnimation()
        {
            BindLinear(20);
            int completed = 0;
            View.OnItemAnimationsCompleted += () => completed++;
            View.PlayAppear();
            StartClock();

            RecyclerViewFixture.CallPrivate(View, "OnDisable");

            Assert.That(View.IsItemAnimating, Is.False);
            Assert.That(completed, Is.EqualTo(1));
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
            }
        }

        [Test]
        public void TemplateOverrideReplacesTheListTransition()
        {
            fixture = new RecyclerViewFixture(new Vector2(200f, 400f), new LinearLayoutManager());
            AnimItem template = fixture.CreateTemplate<AnimItem>(new Vector2(200f, ItemHeight));
            template.gameObject.AddComponent<ItemAnimationOverride>().Appear =
                new ItemTransition { Duration = 1f, Offset = new Vector2(0f, 50f) };
            Settings.Enabled = true;
            fixture.Bind(new Adapter<AnimData>(View)).SetList(BuildData(10));

            View.PlayAppear();

            foreach (AnimItem item in Visible())
            {
                Assert.That(item.Motion.Offset, Is.EqualTo(new Vector2(0f, 50f)), "模板覆盖必须替换列表级过渡。");
                Assert.That(item.GetComponent<CanvasGroup>(), Is.Null, "覆盖不带淡入时不需要 CanvasGroup。");
            }
        }

        [Test]
        public void CanvasGroupIsPreparedOnlyWhenInstancesAreCreated()
        {
            CreateFixture(new LinearLayoutManager(), new Vector2(200f, 400f), new Vector2(200f, ItemHeight), false);
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("no CanvasGroup"));
            BindData(40);

            int groups = fixture.Content.GetComponentsInChildren<CanvasGroup>(true).Length;
            Assert.That(groups, Is.EqualTo(fixture.Content.childCount - 1), "每个实例（不含模板）都必须在创建时备好 CanvasGroup。");

            for (int i = 0; i < 5; i++)
            {
                View.PlayAppear();
                View.CompleteItemAnimations();
            }

            Assert.That(fixture.Content.GetComponentsInChildren<CanvasGroup>(true).Length, Is.EqualTo(groups),
                "动画过程中不允许再添加组件。");
        }

        [Test]
        public void DisabledAnimationsNeverAddCanvasGroups()
        {
            CreateFixture(new LinearLayoutManager(), new Vector2(200f, 400f), new Vector2(200f, ItemHeight), false);
            Settings.Enabled = false;
            BindData(40);
            View.PlayAppear();

            Assert.That(View.IsItemAnimating, Is.False);
            Assert.That(fixture.Content.GetComponentsInChildren<CanvasGroup>(true), Is.Empty);
        }

        // -----------------------------------------------------------------------------------------
        // 性能的确定性断言
        // -----------------------------------------------------------------------------------------

        [Test]
        public void TickAndReplayAreAllocationFree()
        {
            BindLinear(60);
            Settings.Stagger = new ItemStagger { LineInterval = 0.02f, CrossInterval = 0.01f, Jitter = 0.05f };

            // 测试探针自己会往 List 里记进度：先把容量备足，量到的就只有引擎本身。
            foreach (AnimItem item in fixture.Content.GetComponentsInChildren<AnimItem>(true))
            {
                item.Progress.Capacity = 4096;
                item.Progress.Clear();
            }

            // 预热一轮（调度 + 推进 + 完成），首次执行路径不计入。
            double now = T0;
            View.PlayAppear();
            View.TickItemAnimations(now);
            View.TickItemAnimations(now + 0.5d);
            View.CompleteItemAnimations();

            Assert.That(() =>
            {
                View.PlayAppear();
                for (int i = 0; i < 30; i++)
                {
                    now += 0.016d;
                    View.TickItemAnimations(now);
                }
            }, Is.Not.AllocatingGCMemory(), "调度与逐帧推进都不允许分配。");
        }

        [Test]
        public void AnimationsNeitherMissNorDestroyPooledInstances()
        {
            BindLinear(200);
            Settings.Triggers = ItemAnimationTriggers.ScrollIn | ItemAnimationTriggers.Insert;
            scroller.ScrollTo(400f);
            scroller.ScrollTo(0f);
            int misses = Pool.MissCount;
            int destroys = Pool.DestroyCount;

            double now = T0;
            for (int round = 0; round < 10; round++)
            {
                View.PlayAppear();
                scroller.ScrollToDuration(round % 2 == 0 ? 200f : 0f, 1f);
                for (int frame = 0; frame < 8; frame++)
                {
                    RecyclerViewFixture.CallPrivate(scroller, "TickMotion", 0.1f);
                    now += 0.1d;
                    View.TickItemAnimations(now);
                }
            }

            Assert.That(Pool.MissCount, Is.EqualTo(misses), "预热后动画过程不允许实例化新项。");
            Assert.That(Pool.DestroyCount, Is.EqualTo(destroys), "预热后动画过程不允许销毁实例。");
        }

        [Test]
        public void IdleFramesDoNotTouchAnyTransform()
        {
            BindLinear(20);
            View.PlayAppear();
            View.TickItemAnimations(T0);
            View.TickItemAnimations(T0 + 10d);
            Assert.That(View.IsItemAnimating, Is.False);

            foreach (Transform child in fixture.Content)
            {
                child.hasChanged = false;
            }

            for (int i = 0; i < 5; i++)
            {
                RecyclerViewFixture.CallPrivate(View, "LateUpdate");
                View.TickItemAnimations(T0 + 11d + i);
            }

            foreach (Transform child in fixture.Content)
            {
                Assert.That(child.hasChanged, Is.False, child.name + " 在闲置帧被写入。");
            }
        }

        // -----------------------------------------------------------------------------------------
        // P2 搭建：结构动画
        // -----------------------------------------------------------------------------------------

        private ItemAnimator Animator => (ItemAnimator)AnimatorField.GetValue(View);

        private Adapter<AnimData> BindStructure(int count, ItemAnimationTriggers extra = ItemAnimationTriggers.None)
        {
            Adapter<AnimData> adapter = BindLinear(count);
            EnableStructure(extra);
            return adapter;
        }

        /// <summary>
        /// 开启补位与删除（线性缓动、1 秒：进度 = 经过时间），再刷新一次布局，让池按幽灵预算预热
        /// （运行期打开触发项后的下一次布局同样如此）。
        /// </summary>
        private void EnableStructure(ItemAnimationTriggers extra = ItemAnimationTriggers.None)
        {
            Settings.Enabled = true;
            Settings.Triggers = ItemAnimationTriggers.Reflow | ItemAnimationTriggers.Remove | extra;
            Settings.ReflowDuration = 1f;
            Settings.ReflowEase = UITransitionEase.Linear;
            Settings.Remove = new ItemTransition { Duration = 1f, Ease = UITransitionEase.Linear, Fade = 1f };
            View.RequestLayout();
        }

        /// <summary>
        /// 可见项的屏幕位置，按数据身份索引：结构变化后同一条数据换了索引，按身份才能对上。
        /// </summary>
        private Dictionary<object, Vector3> ScreenPositions()
        {
            var positions = new Dictionary<object, Vector3>();
            ViewProvider provider = View.ViewProvider;
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                positions[holder.ItemIdentity] = holder.RectTransform.anchoredPosition3D;
            }

            return positions;
        }

        private Dictionary<object, ViewHolder> InstancesByData()
        {
            var instances = new Dictionary<object, ViewHolder>();
            ViewProvider provider = View.ViewProvider;
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                instances[holder.ItemIdentity] = holder;
            }

            return instances;
        }

        /// <summary>
        /// 场上激活、却不在可见列表里的实例：只能是幽灵项（模板本身是 inactive 的）。
        /// </summary>
        private List<ViewHolder> Ghosts()
        {
            var visible = new HashSet<ViewHolder>();
            ViewProvider provider = View.ViewProvider;
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                visible.Add(provider.GetVisibleViewHolder(i));
            }

            var ghosts = new List<ViewHolder>();
            foreach (Transform child in fixture.Content)
            {
                var holder = child.GetComponent<ViewHolder>();
                if (holder != null && child.gameObject.activeSelf && !visible.Contains(holder))
                {
                    ghosts.Add(holder);
                }
            }

            return ghosts;
        }

        private void AssertPoolBalanced(string message)
        {
            ViewHolderPool pool = Pool;
            int active = 0;
            for (int templateId = 0; templateId < pool.TemplateCapacity; templateId++)
            {
                active += pool.GetActiveCount(templateId);
            }

            Assert.That(Ghosts().Count, Is.EqualTo(View.ItemGhostCount), message + "：场上的幽灵实例数与幽灵计数不符。");
            Assert.That(active, Is.EqualTo(View.ViewProvider.VisibleCount + View.ItemGhostCount),
                message + "：池活跃数必须等于可见数 + 幽灵数。");
        }

        private static void AssertAt(ViewHolder holder, Vector3 expected, string message)
        {
            Assert.That(Vector3.Distance(holder.RectTransform.anchoredPosition3D, expected), Is.LessThan(1e-3f),
                message + "：实际 " + holder.RectTransform.anchoredPosition3D.ToString("F3") + "，期望 " + expected.ToString("F3"));
        }

        // -----------------------------------------------------------------------------------------
        // P2：删除与幽灵项
        // -----------------------------------------------------------------------------------------

        [Test]
        public void RemoveTurnsTheItemIntoAGhostThatFadesInPlace()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            AnimItem removed = VisibleAt(3);
            Vector3 seen = removed.RectTransform.anchoredPosition3D;
            CanvasGroup group = removed.GetComponent<CanvasGroup>();

            adapter.RemoveAt(3);

            Assert.That(Ghosts(), Is.EqualTo(new ViewHolder[] { removed }), "被删除的项必须由原实例留下退场。");
            AssertAt(removed, seen, "幽灵项留在被看见的位置");
            Assert.That(removed.LastKind, Is.EqualTo(ItemAnimationKind.Remove));
            Assert.That(Alpha(removed), Is.EqualTo(1f), "删除过渡从当前外观开始。");
            Assert.That(View.ViewProvider.FindByDataIndex(3), Is.Not.SameAs(removed), "幽灵项不能被按数据查到。");
            Assert.That(group.interactable, Is.False, "幽灵项不可交互。");
            Assert.That(group.blocksRaycasts, Is.False, "幽灵项不挡射线。");
            AssertPoolBalanced("删除当帧");

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);
            Assert.That(Alpha(removed), Is.EqualTo(0.5f).Within(1e-4f));
            AssertAt(removed, seen, "删除过渡中幽灵项不移动");

            View.TickItemAnimations(start + 1.5d);
            Assert.That(View.ItemGhostCount, Is.Zero);
            Assert.That(removed.gameObject.activeSelf, Is.False, "播完必须回池。");
            Assert.That(removed.MotionSlot, Is.EqualTo(-1));
            Assert.That(group.interactable && group.blocksRaycasts, Is.True, "回池后交互恢复为模板上的设置。");
            Assert.That(Alpha(removed), Is.EqualTo(1f), "回池后透明度复位。");
            AssertPoolBalanced("删除结束");
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
            }
        }

        [Test]
        public void SurvivorsReflowFromTheirOldScreenPositions()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            Dictionary<object, Vector3> before = ScreenPositions();

            adapter.RemoveAt(3);

            int moved = 0;
            foreach (AnimItem item in Visible())
            {
                if (!before.TryGetValue(item.ItemIdentity, out Vector3 seen))
                {
                    continue;
                }

                AssertAt(item, seen, "存活项 " + item.DataIndex + " 第一帧必须仍在旧屏幕位置");
                if (item.DataIndex < 3)
                {
                    Assert.That(item.MotionSlot, Is.EqualTo(-1), "没动的项不产生运动。");
                    AssertAtRest(item, "删除点之前的项 " + item.DataIndex);
                    continue;
                }

                moved++;
                Assert.That(item.LastKind, Is.EqualTo(ItemAnimationKind.Reflow));
            }

            Assert.That(moved, Is.GreaterThan(0), "前置条件：删除点之后必须有存活项。");

            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);
            foreach (AnimItem item in Visible())
            {
                if (item.DataIndex >= 3 && before.TryGetValue(item.ItemIdentity, out Vector3 seen))
                {
                    Assert.That(item.Motion.Offset.y, Is.EqualTo((seen.y - item.LayoutPosition.y) * 0.5f).Within(1e-3f),
                        "补位到一半 " + item.DataIndex);
                    AssertComposed(item, "补位中 " + item.DataIndex);
                }
            }

            View.TickItemAnimations(start + 2d);
            Assert.That(View.IsItemAnimating, Is.False);
            AssertPoolBalanced("补位结束");
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
            }
        }

        [Test]
        public void ItemsRevealedByARemovalSlideInWithTheirNeighbours()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            Dictionary<object, Vector3> before = ScreenPositions();

            adapter.RemoveAt(3);

            Vector2 neighbourOffset = VisibleAt(3).Motion.Offset;
            Assert.That(neighbourOffset.y, Is.Not.Zero, "前置条件：删除点之后的存活项在补位。");
            int revealed = 0;
            foreach (AnimItem item in Visible())
            {
                if (before.ContainsKey(item.ItemIdentity))
                {
                    continue;
                }

                revealed++;
                Assert.That(item.LastKind, Is.EqualTo(ItemAnimationKind.Reflow), "从视口外进来的旧数据补位而不是入场。");
                Assert.That(item.Motion.Offset, Is.EqualTo(neighbourOffset), "每组一项时同侧整体平移同样的距离。");
            }

            Assert.That(revealed, Is.GreaterThan(0), "前置条件：删除必须带进新项。");
        }

        [Test]
        public void InsertPushesTheLastVisibleItemOutAsAMoveOutGhost()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            List<AnimItem> before = Visible();
            AnimItem last = before[before.Count - 1];
            Vector3 seen = last.RectTransform.anchoredPosition3D;

            adapter.Insert(2, new AnimData());

            Assert.That(Ghosts(), Is.EqualTo(new ViewHolder[] { last }), "被挤出视口的项必须由原实例滑出。");
            Assert.That(last.LastKind, Is.EqualTo(ItemAnimationKind.MoveOut));
            AssertAt(last, seen, "滑出从旧屏幕位置开始");
            Assert.That(last.DataIndex, Is.EqualTo(before.Count), "滑出项的数据索引是它的新位置。");
            AssertAtRest(VisibleAt(2), "未开 Insert 触发项时插入项直接出现");
            AssertPoolBalanced("插入当帧");

            Vector3 target = last.LayoutPosition;
            Assert.That(target.y, Is.LessThan(seen.y), "新位置在视口下方。");
            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);
            AssertAt(last, (seen + target) * 0.5f, "滑出到一半");

            View.TickItemAnimations(start + 1.5d);
            Assert.That(last.gameObject.activeSelf, Is.False, "滑出结束必须回池。");
            AssertPoolBalanced("滑出结束");
        }

        [Test]
        public void GhostsDrawBelowVisibleItemsButAboveOtherContent()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            Transform decoration = new GameObject("decoration", typeof(RectTransform)).transform;
            decoration.SetParent(fixture.Content, false);
            decoration.SetAsFirstSibling();

            void AssertGhostsBelowVisible(string when)
            {
                int floor = int.MaxValue;
                foreach (AnimItem item in Visible())
                {
                    floor = Mathf.Min(floor, item.RectTransform.GetSiblingIndex());
                }

                foreach (ViewHolder ghost in Ghosts())
                {
                    Assert.That(ghost.RectTransform.GetSiblingIndex(), Is.LessThan(floor),
                        when + "：幽灵项必须画在所有可见项之下，补位项从它上面滑过。");
                }

                Assert.That(decoration.GetSiblingIndex(), Is.Zero, when + "：幽灵项不能沉到 content 下的其他节点之下。");
            }

            // 兄弟顺序只取决于池的出入栈历史：先把要退场的项摆到最上层，退场后必须沉下去。
            List<AnimItem> before = Visible();
            AnimItem pushed = before[before.Count - 1];
            pushed.RectTransform.SetAsLastSibling();
            adapter.Insert(2, new AnimData());
            Assert.That(Ghosts(), Is.EqualTo(new ViewHolder[] { pushed }), "前置条件：插入把最后一项挤成滑出幽灵。");
            AssertGhostsBelowVisible("滑出");

            AnimItem removed = VisibleAt(1);
            removed.RectTransform.SetAsLastSibling();
            adapter.RemoveAt(1);
            Assert.That(Ghosts(), Has.Member(removed), "前置条件：删除留下幽灵项。");
            AssertGhostsBelowVisible("删除");

            View.TickItemAnimations(StartClock() + 1.5d);
            Assert.That(View.ItemGhostCount, Is.Zero);
            AssertPoolBalanced("结束");
        }

        [Test]
        public void ItemsWithoutACanvasGroupNeverBecomeGhosts()
        {
            CreateFixture(new LinearLayoutManager(), new Vector2(200f, 400f), new Vector2(200f, ItemHeight), false);
            Settings.Enabled = false;
            Adapter<AnimData> adapter = BindData(20);
            AnimItem removed = VisibleAt(3);
            Assert.That(removed.GetComponent<CanvasGroup>(), Is.Null, "前置条件：动画关闭时实例不带 CanvasGroup。");

            // 运行期才打开结构动画：此后新建的实例补上 CanvasGroup（告警一次），已在屏幕上的没有。
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("no CanvasGroup"));
            EnableStructure();
            adapter.RemoveAt(3);

            Assert.That(Ghosts(), Has.No.Member(removed), "关不掉交互的实例不能留在场上退场。");
            Assert.That(removed.gameObject.activeSelf, Is.False, "直接回池。");
            AssertPoolBalanced("删除");
        }

        [Test]
        public void MaxGhostsRecyclesTheOverflowImmediately()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            Settings.MaxGhosts = 2;
            View.RequestLayout();

            adapter.RemoveRange(2, 5);

            Assert.That(View.ItemGhostCount, Is.EqualTo(2), "幽灵项不超过上限。");
            AssertPoolBalanced("超出上限");
        }

        [Test]
        public void UndoRemoveResurrectsTheGhostInsteadOfDuplicating()
        {
            Adapter<AnimData> adapter = BindStructure(20, ItemAnimationTriggers.Insert);
            AnimData data = adapter.GetData(3);
            AnimItem removed = VisibleAt(3);
            adapter.RemoveAt(3);
            double start = StartClock();
            View.TickItemAnimations(start + 0.4d);
            float alpha = Alpha(removed);
            Vector3 seen = removed.RectTransform.anchoredPosition3D;
            Assert.That(alpha, Is.EqualTo(0.6f).Within(1e-4f), "前置条件：幽灵项正在淡出。");

            adapter.Insert(3, data);

            Assert.That(VisibleAt(3), Is.SameAs(removed), "撤销删除必须认领正在退场的原实例。");
            Assert.That(Ghosts(), Has.No.Member(removed));
            int bound = 0;
            foreach (Transform child in fixture.Content)
            {
                var holder = child.GetComponent<AnimItem>();
                if (holder != null && child.gameObject.activeSelf && ReferenceEquals(holder.ItemIdentity, data))
                {
                    bound++;
                }
            }

            Assert.That(bound, Is.EqualTo(1), "同一条数据不能同时有两个实例在场上。");
            Assert.That(Alpha(removed), Is.EqualTo(alpha).Within(1e-4f), "从当前外观继续，不跳变。");
            AssertAt(removed, seen, "复活当帧位置不跳变");
            Assert.That(removed.LastKind, Is.EqualTo(ItemAnimationKind.Reflow), "本来就在屏幕上的项补位，不重新入场。");
            Assert.That(removed.GetComponent<CanvasGroup>().interactable, Is.True, "复活后恢复交互。");
            AssertPoolBalanced("复活");

            View.TickItemAnimations(start + 0.5d);
            View.TickItemAnimations(start + 3d);
            Assert.That(View.IsItemAnimating, Is.False);
            AssertPoolBalanced("复活结束");
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
            }
        }

        [Test]
        public void GhostsFollowVisualScrollButStayPutOnCompensation()
        {
            Adapter<AnimData> adapter = BindStructure(60);
            scroller.ScrollTo(400f);
            AnimItem removed = VisibleAt(12);
            adapter.RemoveAt(12);
            Vector3 seen = removed.RectTransform.anchoredPosition3D;
            Assert.That(Ghosts(), Has.Member(removed), "前置条件：删除留下幽灵项。");

            // 视觉滚动：幽灵项跟着内容走。
            scroller.ScrollTo(440f);
            AssertAt(removed, seen + View.LayoutManager.ScrollRenderDelta(40f), "视觉滚动时幽灵项必须随内容平移");

            // 视口上方的删除：锚点补偿改写滚动值，屏幕内容不动，幽灵项也不能动。
            Vector3 beforeCompensation = removed.RectTransform.anchoredPosition3D;
            Dictionary<object, Vector3> before = ScreenPositions();
            adapter.RemoveAt(0);
            AssertAt(removed, beforeCompensation, "锚点补偿不是视觉滚动，幽灵项必须留在原处");
            foreach (AnimItem item in Visible())
            {
                if (before.TryGetValue(item.ItemIdentity, out Vector3 position))
                {
                    AssertAt(item, position, "视口上方的删除不能让可见内容跳动 " + item.DataIndex);
                }
            }

            View.CompleteItemAnimations();
            AssertPoolBalanced("完成");
        }

        // -----------------------------------------------------------------------------------------
        // P2：复用、身份与重建路径
        // -----------------------------------------------------------------------------------------

        [Test]
        public void GridInsertRebuildReusesOnScreenInstances()
        {
            var grid = new GridLayoutManager();
            RecyclerViewFixture.SetField(grid, "cellCount", 3);
            CreateFixture(grid, new Vector2(300f, 400f), new Vector2(100f, ItemHeight));
            Adapter<AnimData> adapter = BindData(60);
            EnableStructure(ItemAnimationTriggers.Insert);
            Dictionary<object, ViewHolder> instances = InstancesByData();
            Dictionary<object, Vector3> before = ScreenPositions();
            int misses = Pool.MissCount;
            int destroys = Pool.DestroyCount;

            AnimData inserted = new AnimData();
            adapter.Insert(1, inserted);

            int reused = 0;
            foreach (AnimItem item in Visible())
            {
                if (ReferenceEquals(item.ItemIdentity, inserted))
                {
                    Assert.That(item.LastKind, Is.EqualTo(ItemAnimationKind.Insert), "插入项入场。");
                    continue;
                }

                Assert.That(item, Is.SameAs(instances[item.ItemIdentity]), "网格整段重建必须按身份复用屏幕上的实例。");
                AssertAt(item, before[item.ItemIdentity], "存活项 " + item.DataIndex + " 从旧位置补位");
                reused++;
            }

            List<ViewHolder> ghosts = Ghosts();
            foreach (ViewHolder ghost in ghosts)
            {
                Assert.That(ghost, Is.SameAs(instances[ghost.ItemIdentity]), "被挤出屏幕的项用原实例退场。");
                Assert.That(((AnimItem)ghost).LastKind, Is.EqualTo(ItemAnimationKind.MoveOut), "被挤出屏幕的项是 MoveOut 幽灵。");
            }

            Assert.That(ghosts.Count, Is.EqualTo(1), "在可见区内插入一项，只把窗口末尾的一项挤出屏幕。");
            Assert.That(reused + ghosts.Count, Is.EqualTo(instances.Count), "原本可见的实例要么留在屏幕上补位，要么作为幽灵退场。");
            Assert.That(Pool.MissCount, Is.EqualTo(misses), "重建不能实例化新项。");
            Assert.That(Pool.DestroyCount, Is.EqualTo(destroys), "重建不能销毁实例。");
            AssertPoolBalanced("网格插入");
        }

        [Test]
        public void GridInsertWithoutTheInsertTriggerAppearsInstantly()
        {
            var grid = new GridLayoutManager();
            RecyclerViewFixture.SetField(grid, "cellCount", 3);
            CreateFixture(grid, new Vector2(300f, 400f), new Vector2(100f, ItemHeight));
            Adapter<AnimData> adapter = BindData(60);
            EnableStructure();

            AnimData inserted = new AnimData();
            adapter.Insert(1, inserted);

            AnimItem item = VisibleAt(1);
            Assert.That(item.ItemIdentity, Is.SameAs(inserted), "前置条件：插入项在屏幕上。");
            Assert.That(item.MotionSlot, Is.EqualTo(-1), "没开 Insert 触发项时，网格与线性一样让插入项直接出现。");
            AssertAtRest(item, "插入项");
            Assert.That(VisibleAt(2).MotionSlot, Is.GreaterThanOrEqualTo(0), "其后的项照常补位。");
        }

        [Test]
        public void MoveAndReverseReflowSurvivorsByIdentity()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            Dictionary<object, ViewHolder> instances = InstancesByData();
            Dictionary<object, Vector3> before = ScreenPositions();

            adapter.Move(0, 4);

            foreach (AnimItem item in Visible())
            {
                Assert.That(item, Is.SameAs(instances[item.ItemIdentity]), "移动后的重建按身份复用实例。");
                AssertAt(item, before[item.ItemIdentity], "移动后 " + item.DataIndex + " 从旧位置补位");
            }

            Assert.That(View.ItemGhostCount, Is.Zero, "可见集合没变，不产生幽灵项。");
            View.CompleteItemAnimations();

            // 倒序：大部分可见数据离开视口（Unknown 推算不出新位置，按删除退场），新进入的数据用入场过渡。
            instances = InstancesByData();
            before = ScreenPositions();
            adapter.Reverse();

            int survivors = 0;
            int entering = 0;
            foreach (AnimItem item in Visible())
            {
                if (instances.TryGetValue(item.ItemIdentity, out ViewHolder previous))
                {
                    survivors++;
                    Assert.That(item, Is.SameAs(previous));
                    AssertAt(item, before[item.ItemIdentity], "倒序后的存活项从旧位置补位");
                }
                else
                {
                    entering++;
                    Assert.That(item.LastKind, Is.EqualTo(ItemAnimationKind.Appear), "推算不出来处的新进项用入场过渡。");
                }
            }

            Assert.That(survivors, Is.GreaterThan(0), "前置条件：倒序后仍有数据留在视口。");
            Assert.That(View.ItemGhostCount, Is.EqualTo(entering), "离开视口的项与进来的项一样多。");
            foreach (ViewHolder ghost in Ghosts())
            {
                Assert.That(((AnimItem)ghost).LastKind, Is.EqualTo(ItemAnimationKind.Remove));
            }

            AssertPoolBalanced("倒序");
        }

        [Test]
        public void SetListNeverReflowsAndReleasesGhosts()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            adapter.RemoveAt(3);
            Assert.That(View.ItemGhostCount, Is.EqualTo(1), "前置条件：有幽灵项在退场。");
            int completed = 0;
            View.OnItemAnimationsCompleted += () => completed++;

            adapter.SetList(BuildData(20));

            Assert.That(View.IsItemAnimating, Is.False, "换数据不做补位。");
            Assert.That(View.ItemGhostCount, Is.Zero, "换数据时幽灵项立即回池。");
            Assert.That(completed, Is.Zero, "换数据途中不回调业务代码。");
            AssertPoolBalanced("SetList");
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
            }

            View.TickItemAnimations(T0);
            Assert.That(completed, Is.EqualTo(1), "下一次推进时通知全部结束，且只通知一次。");
        }

        [Test]
        public void CollapsingAGroupReflowsTheNextHeaderByIdentity()
        {
            fixture = new RecyclerViewFixture(new Vector2(200f, 400f), new LinearLayoutManager());
            fixture.CreateTemplate<NavigationItem>(new Vector2(200f, ItemHeight)).gameObject.AddComponent<CanvasGroup>();
            fixture.CreateTemplate<NavigationItem>(new Vector2(200f, ItemHeight)).gameObject.AddComponent<CanvasGroup>();
            scroller = fixture.AddScroller<Scroller>();
            RecyclerViewFixture.CallPrivate(View, "ConfigureScroller");
            var adapter = fixture.Bind(new GroupAdapter<NavigationData>(View, 1));
            adapter.SetList(new List<NavigationData>());
            for (int type = 0; type < 2; type++)
            {
                for (int i = 0; i < 3; i++)
                {
                    adapter.Add(new NavigationData { TemplateId = 0, Type = type });
                }
            }

            adapter.Expand(0);
            adapter.Expand(4);
            EnableStructure();
            Assert.That(adapter.TryGetDisplayData(4, out NavigationData header), Is.True);
            ViewHolder headerHolder = View.ViewProvider.FindByDataIndex(4);
            Vector3 seen = headerHolder.RectTransform.anchoredPosition3D;

            adapter.Collapse(0);

            // 组头对象由适配器常驻持有，折叠前后是同一个引用：按身份认出来，补位而不是重建。
            Assert.That(adapter.TryGetDisplayData(1, out NavigationData after), Is.True);
            Assert.That(after, Is.SameAs(header), "前置条件：组头对象引用稳定。");
            Assert.That(View.ViewProvider.FindByDataIndex(1), Is.SameAs(headerHolder), "组头必须保留原实例。");
            AssertAt(headerHolder, seen, "组头从旧位置补位");
            Assert.That(View.ItemGhostCount, Is.EqualTo(3), "折叠的子项退场。");
            AssertPoolBalanced("折叠");
        }

        [Test]
        public void ResizeReflowsTheItemsBelow()
        {
            fixture = new RecyclerViewFixture(new Vector2(200f, 400f), new LinearLayoutManager { VariableItemLength = true });
            fixture.CreateTemplate<DeclaredLengthItem>(new Vector2(200f, ItemHeight)).gameObject.AddComponent<CanvasGroup>();
            scroller = fixture.AddScroller<Scroller>();
            RecyclerViewFixture.CallPrivate(View, "ConfigureScroller");
            Adapter<DeclaredLengthData> adapter = fixture.Bind(new Adapter<DeclaredLengthData>(View));
            var data = new List<DeclaredLengthData>();
            for (int i = 0; i < 20; i++)
            {
                data.Add(new DeclaredLengthData { Length = 56f });
            }

            adapter.SetList(data);
            EnableStructure();
            Dictionary<object, Vector3> before = ScreenPositions();

            data[2].Length += 40f;
            adapter.NotifyItemChanged(2, true);

            int below = 0;
            ViewProvider provider = View.ViewProvider;
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                if (!before.TryGetValue(holder.ItemIdentity, out Vector3 seen))
                {
                    continue;
                }

                AssertAt(holder, seen, "改高后 " + holder.DataIndex + " 从旧位置补位");
                if (holder.DataIndex > 2)
                {
                    below++;
                    Assert.That(holder.LayoutPosition.y, Is.EqualTo(seen.y - 40f).Within(0.5f), "改高项之后的项下移了改高量。");
                }
                else if (holder.DataIndex < 2)
                {
                    Assert.That(holder.MotionSlot, Is.EqualTo(-1), "改高项之前的项不动。");
                }
            }

            Assert.That(below, Is.GreaterThan(0), "前置条件：改高项之后有存活项。");
            AssertPoolBalanced("改高");
        }

        // -----------------------------------------------------------------------------------------
        // P2：事务边界、退化与生命周期
        // -----------------------------------------------------------------------------------------

        [Test]
        public void StructureChangeMapsIndexesWithoutTouchingTheData()
        {
            StructureChange insert = StructureChange.Inserted(3, 2);
            Assert.That(insert.NewIndexOf(2), Is.EqualTo(2));
            Assert.That(insert.NewIndexOf(3), Is.EqualTo(5));
            Assert.That(insert.RegionOf(2), Is.EqualTo(0));
            Assert.That(insert.RegionOf(4), Is.EqualTo(1));
            Assert.That(insert.RegionOf(5), Is.EqualTo(2));

            StructureChange remove = StructureChange.Removed(3, 2);
            Assert.That(remove.NewIndexOf(2), Is.EqualTo(2));
            Assert.That(remove.NewIndexOf(3), Is.EqualTo(-1));
            Assert.That(remove.NewIndexOf(4), Is.EqualTo(-1));
            Assert.That(remove.NewIndexOf(5), Is.EqualTo(3));
            Assert.That(remove.RegionOf(3), Is.EqualTo(2), "删除没有中间段，变化点之后都在同一侧。");

            StructureChange resize = StructureChange.Resized(3, 1);
            Assert.That(resize.NewIndexOf(7), Is.EqualTo(7));
            Assert.That(resize.RegionOf(3), Is.EqualTo(1));

            Assert.That(StructureChange.Merge(insert, StructureChange.Inserted(5, 1)).Count, Is.EqualTo(3), "紧邻的插入合并为一段。");
            Assert.That(StructureChange.Merge(insert, remove).Kind, Is.EqualTo(StructureChangeKind.Unknown));
            Assert.That(StructureChange.Unknown.NewIndexOf(4), Is.EqualTo(-1));
            Assert.That(StructureChange.Unknown.RegionOf(4), Is.EqualTo(-1));
        }

        [Test]
        public void NestedUpdateScopesCommitOnceAtTheOutermost()
        {
            BindStructure(20);
            ItemAnimator animator = Animator;

            animator.BeginUpdate(StructureChange.Removed(3, 1), ItemAnimationKind.Appear, 0, 0);
            animator.BeginUpdate(StructureChange.Inserted(5, 1), ItemAnimationKind.Appear, 0, 0);
            Assert.That(animator.IsRetaining, Is.True);
            animator.EndUpdate(1);
            Assert.That(animator.IsRetaining, Is.True, "嵌套作用域结束不能提交。");
            animator.EndUpdate(1);

            Assert.That(animator.IsRetaining, Is.False, "最外层结束时提交。");
            Assert.That(View.IsItemAnimating, Is.False, "没有实际变化的事务不产生运动。");
            AssertPoolBalanced("空事务");
        }

        [Test]
        public void ExceptionInsideATransactionLeaksNothing()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            foreach (AnimItem item in fixture.Content.GetComponentsInChildren<AnimItem>(true))
            {
                item.ThrowOnBind = true;
            }

            // 删除会带进一个新项，它的绑定抛异常：事务照样提交，scrap 里不能留下实例。
            Assert.That(() => adapter.RemoveAt(3), Throws.InstanceOf<InvalidOperationException>());
            Assert.That(Animator.IsRetaining, Is.False, "异常后事务必须已提交。");
            AssertPoolBalanced("异常后");

            foreach (AnimItem item in fixture.Content.GetComponentsInChildren<AnimItem>(true))
            {
                item.ThrowOnBind = false;
            }

            adapter.RemoveAt(0);
            View.CompleteItemAnimations();
            Assert.That(View.ItemGhostCount, Is.Zero);
            AssertPoolBalanced("恢复后");
        }

        [Test]
        public void CircleLayoutKeepsStructureChangesInstant()
        {
            CreateFixture(new CircleLayoutManager(), new Vector2(240f, 240f), new Vector2(40f, 40f));
            Adapter<AnimData> adapter = BindData(10);
            EnableStructure();

            adapter.RemoveAt(2);

            Assert.That(View.IsItemAnimating, Is.False, "环绕布局不支持结构动画，保持瞬时。");
            Assert.That(View.ItemGhostCount, Is.Zero);
            AssertPoolBalanced("Circle 删除");
        }

        [Test]
        public void LoopAdapterKeepsStructureChangesInstant()
        {
            CreateFixture(new LinearLayoutManager(), new Vector2(200f, 400f), new Vector2(200f, ItemHeight));
            var adapter = fixture.Bind(new LoopAdapter<AnimData>(View));
            adapter.SetList(BuildData(20));
            EnableStructure();

            adapter.RemoveAt(2);

            Assert.That(View.IsItemAnimating, Is.False, "Loop 数据有多份副本、身份有歧义，结构变化保持瞬时。");
            Assert.That(View.ItemGhostCount, Is.Zero);
            AssertPoolBalanced("Loop 删除");
        }

        [Test]
        public void ReflowInterruptedByAnotherChangeContinuesFromTheCurrentPresentation()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            adapter.RemoveAt(3);
            double start = StartClock();
            View.TickItemAnimations(start + 0.5d);
            Dictionary<object, Vector3> mid = ScreenPositions();

            adapter.RemoveAt(1);

            foreach (AnimItem item in Visible())
            {
                if (mid.TryGetValue(item.ItemIdentity, out Vector3 position))
                {
                    AssertAt(item, position, "补位途中再变化，从当前外观重定向 " + item.DataIndex);
                }
            }

            AssertPoolBalanced("重定向");
            View.TickItemAnimations(start + 0.6d);
            View.TickItemAnimations(start + 5d);
            Assert.That(View.IsItemAnimating, Is.False);
            AssertPoolBalanced("重定向结束");
            foreach (AnimItem item in Visible())
            {
                AssertAtRest(item, "item " + item.DataIndex);
            }
        }

        [Test]
        public void DisableReleasesGhosts()
        {
            Adapter<AnimData> adapter = BindStructure(20);
            adapter.RemoveAt(3);
            Assert.That(View.ItemGhostCount, Is.EqualTo(1));

            RecyclerViewFixture.CallPrivate(View, "OnDisable");

            Assert.That(View.ItemGhostCount, Is.Zero, "隐藏时幽灵项立即回池。");
            AssertPoolBalanced("隐藏");
        }

        // -----------------------------------------------------------------------------------------
        // P2：性能的确定性断言
        // -----------------------------------------------------------------------------------------

        [Test]
        public void ConsecutiveRemovesNeitherInstantiateNorDestroy()
        {
            Adapter<AnimData> adapter = BindStructure(60);
            int misses = Pool.MissCount;
            int destroys = Pool.DestroyCount;

            double now = StartClock();
            for (int i = 0; i < 15; i++)
            {
                adapter.RemoveAt(2 + i % 5);
                now += 0.1d;
                View.TickItemAnimations(now);
                AssertPoolBalanced("第 " + i + " 次删除");
            }

            View.TickItemAnimations(now + 5d);
            Assert.That(View.ItemGhostCount, Is.Zero);
            Assert.That(Pool.MissCount, Is.EqualTo(misses), "幽灵预算已预热：连续删除不能实例化。");
            Assert.That(Pool.DestroyCount, Is.EqualTo(destroys), "幽灵回池不能超出池容量被销毁。");
            AssertPoolBalanced("连续删除结束");
        }

        [Test]
        public void FullWindowChangeWithGhostsNeitherInstantiatesNorDestroys()
        {
            // 事务的峰值：scrap 扣着整窗旧实例，新窗口另取一整窗，之前的幽灵项还在退场。
            // 池吃紧时幽灵项让位，峰值落在预算 w + max(w, MaxGhosts) 之内。
            Adapter<AnimData> adapter = BindStructure(60);
            int misses = Pool.MissCount;
            int destroys = Pool.DestroyCount;
            double now = StartClock();
            for (int i = 0; i < 4; i++)
            {
                adapter.RemoveAt(1);
            }

            Assert.That(View.ItemGhostCount, Is.EqualTo(4), "前提：已有删除中的幽灵项。");
            View.TickItemAnimations(now + 0.5d);

            // 倒序后可见数据整窗更替，旧窗口全部退场；再倒序回来，退场中的旧窗口被认领复活。
            adapter.Reverse();
            AssertPoolBalanced("倒序");
            Assert.That(Pool.MissCount, Is.EqualTo(misses), "整窗更替不能实例化：幽灵项应让位。");
            adapter.Reverse();
            AssertPoolBalanced("倒序回来");
            Assert.That(Pool.MissCount, Is.EqualTo(misses), "倒序回来不能实例化。");

            // 懒启动：新幽灵项在下一次推进时才起算。
            View.TickItemAnimations(now + 1d);
            View.TickItemAnimations(now + 5d);
            Assert.That(View.ItemGhostCount, Is.Zero);
            Assert.That(Pool.DestroyCount, Is.EqualTo(destroys), "回池的实例不能超出池容量被销毁。");
            AssertPoolBalanced("结束");
        }

        [Test]
        public void StructureBudgetIsReservedPerTemplate()
        {
            fixture = new RecyclerViewFixture(new Vector2(200f, 400f), new MixedLayoutManager());
            fixture.CreateTemplate<ScrollProbeItem>(new Vector2(200f, ItemHeight)).gameObject.AddComponent<CanvasGroup>();
            fixture.CreateTemplate<ScrollProbeItem>(new Vector2(200f, ItemHeight)).gameObject.AddComponent<CanvasGroup>();
            scroller = fixture.AddScroller<Scroller>();
            RecyclerViewFixture.CallPrivate(View, "ConfigureScroller");
            var adapter = fixture.Bind(new MixedAdapter<ScrollProbeData>(View));
            var data = new List<ScrollProbeData>();
            for (int i = 0; i < 40; i++)
            {
                // 只有首项用模板 1：它在窗口里只占 1 项。
                data.Add(new ScrollProbeData { TemplateId = i == 0 ? 1 : 0 });
            }

            adapter.SetList(data);
            EnableStructure();

            ViewHolderPool pool = Pool;
            Assert.That(pool.GetActiveCount(1) + pool.GetFreeCount(1), Is.EqualTo(3),
                "窗口里只有 1 项的模板：1 项 + 1 项滚动余量 + 预算 max(1, MaxGhosts = 0)，不能按整窗预留。");

            int misses = pool.MissCount;
            int destroys = pool.DestroyCount;
            ScrollProbeData first = data[0];
            adapter.RemoveAt(0);
            adapter.Insert(0, first);
            adapter.RemoveRange(0, 5);
            View.TickItemAnimations(StartClock() + 5d);

            Assert.That(View.ItemGhostCount, Is.Zero);
            Assert.That(pool.MissCount, Is.EqualTo(misses), "按模板预留的预算下，结构动画不能实例化。");
            Assert.That(pool.DestroyCount, Is.EqualTo(destroys), "按模板预留的预算下，结构动画不能销毁。");
            AssertPoolBalanced("多模板结构变化");
        }

        [Test]
        public void StructureAnimationsAreAllocationFree()
        {
            Adapter<AnimData> adapter = BindStructure(60, ItemAnimationTriggers.Insert);
            double now = StartClock();

            void Cycle()
            {
                AnimData data = adapter.GetData(3);
                adapter.RemoveAt(3);
                for (int i = 0; i < 5; i++)
                {
                    now += 0.05d;
                    View.TickItemAnimations(now);
                }

                scroller.ScrollTo(40f);
                scroller.ScrollTo(0f);
                adapter.Insert(3, data);
                for (int i = 0; i < 30; i++)
                {
                    now += 0.05d;
                    View.TickItemAnimations(now);
                }
            }

            // 预热一轮：首次执行路径与各缓冲区的扩容不计入。
            Cycle();
            // 测试探针自己会往 List 里记进度：先把容量备足（含预热时新建的实例），量到的就只有引擎本身。
            foreach (AnimItem item in fixture.Content.GetComponentsInChildren<AnimItem>(true))
            {
                item.Progress.Capacity = 4096;
                item.Progress.Clear();
            }

            Assert.That(new TestDelegate(Cycle), Is.Not.AllocatingGCMemory(), "删除、幽灵跟随滚动、复活、补位推进都不允许分配。");
            AssertPoolBalanced("零分配循环");
        }
    }
}
