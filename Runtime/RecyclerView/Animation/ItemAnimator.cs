using System;
using AlicizaX.UI.Runtime;
using Unity.Profiling;
using UnityEngine;

namespace AlicizaX.UI
{
    /// <summary>
    /// 列表项动画引擎：把动画请求变成每帧的运动层状态（<see cref="ViewHolder.SetMotion"/>）。
    /// 由 RecyclerView 独占持有，只在其 LateUpdate 推进。运行态是稠密结构体数组加 holder 上的槽位：
    /// 调度、完成、改绑都是 O(1)，Tick 为 O(运行数)，闲置时只有一次整数判断。
    /// 结构变化（增删、移动、排序、改高）包在更新作用域里成为一次事务：开始时记下可见项的屏幕态，期间回收的项进 scrap
    /// 保持原样，提交时存活项从旧屏幕态补位（FLIP），scrap 里剩下的项变成幽灵项退场后回收。
    /// </summary>
    internal sealed class ItemAnimator
    {
        private static readonly ProfilerMarker TickMarker = new ProfilerMarker("RecyclerView.ItemAnimator.Tick");

        private readonly ItemAnimationSettings settings;
        private readonly ItemAnimationOverride[] overrides;
        private ViewProvider provider;

        private Motion[] motions = new Motion[16];
        private int count;
        private int ghostCount;
        private float observedScroll;
        private bool completionPending;

        private ViewHolder[] batch = new ViewHolder[16];
        private float[] batchSpreads = new float[16];
        private int batchCount;
        private int updateDepth;
        private int batchSerial;
        private ItemAnimationKind batchKind;
        private int batchDataStart;
        private int batchDataCount;

        private bool retaining;
        private int structureSerial;
        private StructureChange structureChange;

        private bool pendingAppear;
        private StructureChange pendingChange;

        public ItemAnimator(ItemAnimationSettings settings, ViewHolder[] templates)
        {
            this.settings = settings;
            overrides = new ItemAnimationOverride[templates.Length];
            for (int i = 0; i < templates.Length; i++)
            {
                if (templates[i] != null)
                {
                    templates[i].TryGetComponent(out overrides[i]);
                }
            }
        }

        /// <summary>
        /// 正在运行（含延迟中、含幽灵项）的运动数。
        /// </summary>
        public int Count => count;

        /// <summary>
        /// 正在退场的幽灵项数（删除中、滑出中）。它们不在可见列表里，但仍占着对象池的活跃实例。
        /// </summary>
        public int GhostCount => ghostCount;

        /// <summary>
        /// 结构事务进行中：ViewProvider 回收的项进 scrap 而不入池，分配时先按身份从 scrap 和幽灵项里认领。
        /// </summary>
        public bool IsRetaining => retaining;

        /// <summary>
        /// 绑定实例来源。ViewProvider 构造时调用一次：提交事务要遍历可见项、认领 scrap、回收幽灵项。
        /// </summary>
        public void Attach(ViewProvider viewProvider)
        {
            provider = viewProvider;
        }

        public bool Allows(ItemAnimationTriggers trigger)
        {
            return settings.Enabled && (settings.Triggers & trigger) != 0;
        }

        public bool RequiresCanvasGroup(int templateId)
        {
            return NeedsCanvasGroup(settings, OverrideOf(templateId));
        }

        /// <summary>
        /// 模板生效的入场过渡：模板上挂了 <see cref="ItemAnimationOverride"/> 就用它，否则用列表级配置。
        /// </summary>
        internal static ItemTransition ResolveAppear(ItemAnimationSettings settings, ItemAnimationOverride animationOverride)
        {
            return animationOverride != null ? animationOverride.Appear : settings.Appear;
        }

        internal static ItemTransition ResolveRemove(ItemAnimationSettings settings, ItemAnimationOverride animationOverride)
        {
            return animationOverride != null ? animationOverride.Remove : settings.Remove;
        }

        /// <summary>
        /// 模板根节点是否需要 CanvasGroup：入场带淡入，或开了结构动画（补位继承透明度、删除淡出、幽灵项要关交互）。
        /// 运行时与 Inspector 诊断共用这一条规则。
        /// </summary>
        internal static bool NeedsCanvasGroup(ItemAnimationSettings settings, ItemAnimationOverride animationOverride)
        {
            return settings.Enabled &&
                   (ResolveAppear(settings, animationOverride).Fade > 0f ||
                    (settings.Triggers & (ItemAnimationTriggers.Reflow | ItemAnimationTriggers.Remove)) != 0);
        }

        #region 更新作用域

        /// <summary>
        /// 打开更新作用域。作用域内新绑定、且数据索引落在 [dataStart, dataStart + dataCount) 的可见项收集成一批，
        /// 最外层作用域结束时统一错峰调度；dataCount 为 0 只用来屏蔽嵌套批次。
        /// <paramref name="change"/> 不为 None、结构动画可用且屏幕上有东西时，同时打开结构事务（见 <see cref="Commit"/>）。
        /// 嵌套作用域（测量修正、锚点恢复引起的滚动回调等）并入最外层，嵌套里的结构变化并入本次事务。
        /// </summary>
        public void BeginUpdate(in StructureChange change, ItemAnimationKind kind, int dataStart, int dataCount)
        {
            if (updateDepth++ > 0)
            {
                if (retaining && change.Kind != StructureChangeKind.None)
                {
                    structureChange = StructureChange.Merge(structureChange, change);
                }

                return;
            }

            batchKind = kind;
            batchDataStart = dataStart;
            batchDataCount = dataCount;
            batchSerial = NextSerial(batchSerial);
            if (change.Kind != StructureChangeKind.None && CanAnimateStructure() &&
                (provider.VisibleCount > 0 || ghostCount > 0))
            {
                OpenTransaction(change);
            }
        }

        /// <summary>
        /// flush 的更新作用域由挂起请求决定：入场请求优先，其次是挂起的插入，其余不入场。挂起请求在这里消费。
        /// 挂起的结构变化一律按 Unknown 提交：推迟期间滚动新绑定的项已按新索引绑定，旧索引只对一部分可见项成立；
        /// 按身份补位不依赖索引。
        /// </summary>
        public void BeginDeferredUpdate()
        {
            StructureChange change = pendingChange.Kind == StructureChangeKind.None ? default : StructureChange.Unknown;
            if (pendingAppear)
            {
                BeginUpdate(change, ItemAnimationKind.Appear, 0, int.MaxValue);
            }
            else if (pendingChange.Kind == StructureChangeKind.Insert && Allows(ItemAnimationTriggers.Insert))
            {
                BeginUpdate(change, ItemAnimationKind.Insert, pendingChange.Index, pendingChange.Count);
            }
            else
            {
                BeginUpdate(change, ItemAnimationKind.Appear, 0, 0);
            }

            ClearPending();
        }

        /// <summary>
        /// 记一个新绑定的可见项。批次结束前它若被回收或改绑（<see cref="Detach"/>），印记失效，不会被调度。
        /// </summary>
        public void Collect(ViewHolder holder)
        {
            if (updateDepth == 0 ||
                (uint)(holder.DataIndex - batchDataStart) >= (uint)batchDataCount ||
                holder.BatchStamp == batchSerial)
            {
                return;
            }

            holder.BatchStamp = batchSerial;
            if (batchCount == batch.Length)
            {
                Array.Resize(ref batch, batchCount * 2);
                Array.Resize(ref batchSpreads, batchCount * 2);
            }

            batch[batchCount++] = holder;
        }

        /// <summary>
        /// 关闭作用域。最外层先提交结构事务再调度入场批次：同一项既补位又入场时以入场为准。
        /// </summary>
        public void EndUpdate(int unit)
        {
            if (updateDepth == 0 || --updateDepth > 0)
            {
                return;
            }

            unit = Mathf.Max(1, unit);
            if (retaining)
            {
                Commit(unit);
            }

            // 只留印记仍有效的项：回收/改绑过的印记已被清掉；回收后又被重新收集的项会出现两次，消费印记后只留一次。
            int valid = 0;
            for (int i = 0; i < batchCount; i++)
            {
                ViewHolder holder = batch[i];
                batch[i] = null;
                if (holder.BatchStamp != batchSerial)
                {
                    continue;
                }

                holder.BatchStamp = 0;
                batch[valid++] = holder;
            }

            batchCount = 0;
            if (valid > 0)
            {
                ScheduleBatch(valid, unit);
            }
        }

        /// <summary>
        /// 错峰公式（整批按布局索引排序后逐项计算，每批独立编号）：
        ///   line = ⌊index / unit⌋ − firstLine，col = index − ⌊index / unit⌋·unit，Order 先变换 line/col；
        ///   delay = StartDelay + line·LineInterval + col·CrossInterval + Jitter·Hash01(dataIndex)。
        /// 跨度（delay − StartDelay）的最大值超过 MaxSpread 时整批等比压缩，长列表不会拖太久。
        /// unit 为 1 时退化为"逐个"；网格用 CrossInterval + Jitter 做出"并排但略有先后"。
        /// </summary>
        private void ScheduleBatch(int n, int unit)
        {
            SortBatchByLayoutIndex(n);

            ItemStagger stagger = settings.Stagger;
            int firstLine = FloorDiv(batch[0].Index, unit);
            int lastLine = FloorDiv(batch[n - 1].Index, unit) - firstLine;
            float maxSpread = 0f;
            for (int i = 0; i < n; i++)
            {
                ViewHolder holder = batch[i];
                int line = FloorDiv(holder.Index, unit);
                int col = holder.Index - line * unit;
                line -= firstLine;

                float lineRank = line;
                float colRank = col;
                switch (stagger.Order)
                {
                    case StaggerOrder.Reverse:
                        lineRank = lastLine - line;
                        colRank = unit - 1 - col;
                        break;
                    case StaggerOrder.CenterOut:
                        lineRank = Mathf.Abs(line - lastLine * 0.5f);
                        colRank = Mathf.Abs(col - (unit - 1) * 0.5f);
                        break;
                }

                float spread = lineRank * stagger.LineInterval + colRank * stagger.CrossInterval +
                               stagger.Jitter * Hash01(holder.DataIndex);
                batchSpreads[i] = spread;
                if (spread > maxSpread)
                {
                    maxSpread = spread;
                }
            }

            float compress = stagger.MaxSpread > 0f && maxSpread > stagger.MaxSpread ? stagger.MaxSpread / maxSpread : 1f;
            for (int i = 0; i < n; i++)
            {
                ViewHolder holder = batch[i];
                batch[i] = null;
                ItemTransition appear = ResolveAppear(settings, OverrideOf(holder.TemplateId));
                Start(holder, batchKind, appear.Endpoint, MotionState.Identity, appear.Duration,
                    stagger.StartDelay + batchSpreads[i] * compress, appear.Ease, appear.Curve);
            }
        }

        private void SortBatchByLayoutIndex(int n)
        {
            // 收集顺序基本就是布局顺序，插入排序接近 O(n) 且不分配。
            for (int i = 1; i < n; i++)
            {
                ViewHolder key = batch[i];
                int keyIndex = key.Index;
                int j = i - 1;
                while (j >= 0 && batch[j].Index > keyIndex)
                {
                    batch[j + 1] = batch[j];
                    j--;
                }

                batch[j + 1] = key;
            }
        }

        #endregion

        #region 结构事务

        /// <summary>
        /// 结构动画的前提：触发项开了其一；渲染位置沿滚动轴线性（幽灵项才能跟着内容走）；不是 Loop 适配器（数据有多份副本，身份有歧义）。
        /// </summary>
        private bool CanAnimateStructure()
        {
            return settings.Enabled &&
                   (settings.Triggers & (ItemAnimationTriggers.Reflow | ItemAnimationTriggers.Remove)) != 0 &&
                   provider.LayoutManager.SupportsStructureAnimations &&
                   !LoopVirtualRange.IsLooping(provider.Adapter);
        }

        /// <summary>
        /// 结构动画的池预算（唯一定义）：窗口里有 w 个实例的模板，在窗口之外再预热 max(w, MaxGhosts) 个。
        ///   事务中 scrap 最多扣着该模板整窗的旧实例，与新窗口并存，峰值 2w；
        ///   提交后是 w + 该模板的幽灵项，超出预算的幽灵项让位（见 <see cref="ReclaimGhost"/>）。
        /// 所以预热之后结构动画既不实例化也不销毁。按模板计：多模板列表只为各模板自己的那份窗口预留。
        /// 结构动画不可用时为 0。
        /// </summary>
        public int StructureBudget(int templateWindowCount)
        {
            return CanAnimateStructure() ? Mathf.Max(templateWindowCount, settings.MaxGhosts) : 0;
        }

        /// <summary>
        /// FLIP 的 First：记下每个可见项此刻的屏幕态，此后回收的项进 scrap 而不入池。
        /// </summary>
        private void OpenTransaction(in StructureChange change)
        {
            retaining = true;
            structureChange = change;
            structureSerial = NextSerial(structureSerial);
            int visibleCount = provider.VisibleCount;
            for (int i = 0; i < visibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                if (holder != null)
                {
                    Capture(holder, holder.DataIndex);
                }
            }
        }

        private void Capture(ViewHolder holder, int dataIndex)
        {
            holder.Snapshot = new ItemSnapshot
            {
                Stamp = structureSerial,
                DataIndex = dataIndex,
                Layout = holder.LayoutPosition,
                EffectScale = holder.EffectScale,
                Motion = holder.Motion
            };
        }

        /// <summary>
        /// 幽灵项复活：数据又回到视口（撤销删除、移回来）时直接认领正在退场的实例，不会同时出现两份。
        /// 运动摘掉但不写终态，当前外观记成快照，提交时从这里补位。只在事务内调用。
        /// </summary>
        public ViewHolder TakeGhost(int templateId, object identity)
        {
            for (int i = 0; ghostCount > 0 && i < count; i++)
            {
                ViewHolder holder = motions[i].Holder;
                if (!motions[i].Ghost || holder.TemplateId != templateId || !ReferenceEquals(holder.ItemIdentity, identity))
                {
                    continue;
                }

                Interrupt(holder);
                holder.SetGhost(false);
                Capture(holder, -1);
                return holder;
            }

            return null;
        }

        /// <summary>
        /// 池吃紧时幽灵项让位：该模板的空闲实例用完时，最快结束的那个幽灵项立刻退场入池，供这次分配使用。
        /// 幽灵项只是退场装饰，提前收掉一个远比实例化一个新项（以及事后超出池上限时的销毁）便宜。
        /// 只在池空时扫描，O(运行数)。
        /// </summary>
        public void ReclaimGhost(int templateId)
        {
            int victim = -1;
            double victimEnd = double.PositiveInfinity;
            for (int i = 0; ghostCount > 0 && i < count; i++)
            {
                ref Motion motion = ref motions[i];
                if (!motion.Ghost || motion.Holder.TemplateId != templateId)
                {
                    continue;
                }

                // 还没起算的（NaN）最晚结束。
                double end = double.IsNaN(motion.Start) ? double.PositiveInfinity : motion.Start + motion.Delay + motion.Duration;
                if (victim < 0 || end < victimEnd)
                {
                    victim = i;
                    victimEnd = end;
                }
            }

            if (victim >= 0)
            {
                Finish(victim);
            }
        }

        /// <summary>
        /// 布局与锚点恢复全部完成后提交（FLIP 的 Last → Invert → Play）：
        /// 1. 存活项（有本次快照）从旧屏幕态补位到新布局；视觉连续的（没动，或在播的运动刚好接得上）保持原样。
        /// 2. 新进视口的旧数据（无快照、不在插入段、不入场）：每组一项且变化是插入/删除/改高时，变化点同一侧的项整体平移同样的距离，
        ///    沿用同侧存活项的位移从视口外滑入；推算不出时用入场过渡。
        /// 3. scrap 里剩下的项：数据还在（算得出新索引）就滑向新位置后回收（MoveOut），已删除就在原处播删除过渡后回收（Remove）；
        ///    对应触发项没开、幽灵项已满或过渡是瞬时的，直接回收。
        /// </summary>
        private void Commit(int unit)
        {
            retaining = false;
            try
            {
                bool reflow = Allows(ItemAnimationTriggers.Reflow);
                CommitVisible(unit, reflow);
                CommitScrap(reflow);
            }
            finally
            {
                // 回调抛异常也不能把 scrap 里的实例留在场上。
                while (provider.TryTakeScrap(out ViewHolder holder))
                {
                    Retire(holder);
                }

                SyncScroll();
            }
        }

        private void CommitVisible(int unit, bool reflow)
        {
            Vector3 headShift = default;
            Vector3 tailShift = default;
            bool hasHead = false;
            bool hasTail = false;
            int visibleCount = provider.VisibleCount;
            for (int i = 0; i < visibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                if (holder == null || holder.Snapshot.Stamp != structureSerial)
                {
                    continue;
                }

                if (holder.BatchStamp == batchSerial)
                {
                    // 显式入场照常重播；插入批次收到的是本来就在屏幕上的项（撤销删除复活的幽灵项），补位而不是入场。
                    if (batchKind == ItemAnimationKind.Appear)
                    {
                        continue;
                    }

                    holder.BatchStamp = 0;
                }

                if (unit == 1 && holder.Snapshot.DataIndex >= 0)
                {
                    int region = structureChange.RegionOf(holder.DataIndex);
                    if (region == 0 && !hasHead)
                    {
                        headShift = holder.Snapshot.Layout - holder.LayoutPosition;
                        hasHead = true;
                    }
                    else if (region == 2 && !hasTail)
                    {
                        tailShift = holder.Snapshot.Layout - holder.LayoutPosition;
                        hasTail = true;
                    }
                }

                ReflowSurvivor(holder, reflow);
            }

            if (!reflow)
            {
                return;
            }

            for (int i = 0; i < visibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                if (holder == null || holder.Snapshot.Stamp == structureSerial || holder.BatchStamp == batchSerial)
                {
                    continue;
                }

                int region = structureChange.RegionOf(holder.DataIndex);
                if (region == 1 && structureChange.Kind == StructureChangeKind.Insert)
                {
                    // 插入的项归 Insert 触发项管：没开就直接出现，与每组几项无关。
                    continue;
                }

                // 同侧位移只在每组一项时记下（见上），网格这里落到入场过渡。
                if (region == 0 && hasHead || region == 2 && hasTail)
                {
                    Vector3 shift = region == 0 ? headShift : tailShift;
                    MotionState from = MotionState.Identity;
                    from.Offset = new Vector2(shift.x, shift.y);
                    StartReflow(holder, ItemAnimationKind.Reflow, from, false);
                    continue;
                }

                ItemTransition appear = ResolveAppear(settings, OverrideOf(holder.TemplateId));
                Start(holder, ItemAnimationKind.Appear, appear.Endpoint, MotionState.Identity, appear.Duration, 0f,
                    appear.Ease, appear.Curve);
            }
        }

        /// <summary>
        /// 存活项补位。视觉连续（在播的运动在新布局下刚好接得上，或静止且没动）就保持原样，静止项因此零写入。
        /// 没开补位时，复活的幽灵项直接回到静止态，在播的运动在新布局下照常继续（与无动画时一样跳到新位置）。
        /// </summary>
        private void ReflowSurvivor(ViewHolder holder, bool reflow)
        {
            MotionState from = Invert(holder);
            bool running = holder.MotionSlot >= 0;
            if (MotionState.Diff(from, holder.Motion) == MotionChannels.None &&
                (running || MotionState.Diff(from, MotionState.Identity) == MotionChannels.None))
            {
                return;
            }

            if (reflow)
            {
                StartReflow(holder, ItemAnimationKind.Reflow, from, false);
            }
            else if (!running)
            {
                Land(holder, MotionState.Identity);
            }
        }

        private void CommitScrap(bool reflow)
        {
            bool remove = Allows(ItemAnimationTriggers.Remove);
            int ghostLimit = settings.MaxGhosts > 0 ? settings.MaxGhosts : provider.VisibleCount;
            int floor = -1;
            while (provider.TryTakeScrap(out ViewHolder holder))
            {
                // 事务里才分配又回收的项从没上过屏；幽灵项已满时多出来的直接回收；
                // 没有 CanvasGroup 的实例关不掉交互（运行期才打开结构动画、模板又没挂），不能变成幽灵项。
                if (holder.Snapshot.Stamp != structureSerial || ghostCount >= ghostLimit || !holder.CanBeGhost)
                {
                    Retire(holder);
                    continue;
                }

                int newIndex = structureChange.NewIndexOf(holder.Snapshot.DataIndex);
                if (newIndex >= 0)
                {
                    if (!reflow || settings.ReflowDuration <= 0f)
                    {
                        Retire(holder);
                        continue;
                    }

                    // 数据还在，只是被挤出视口：滑向新位置后回收。
                    holder.SetTemplate(holder.TemplateId, newIndex, newIndex, holder.RecyclerView);
                    provider.LayoutManager.Layout(holder, newIndex);
                    SinkBelowVisible(holder, ref floor);
                    StartReflow(holder, ItemAnimationKind.MoveOut, Invert(holder), true);
                    continue;
                }

                ItemTransition transition = ResolveRemove(settings, OverrideOf(holder.TemplateId));
                if (!remove || transition.Duration <= 0f)
                {
                    Retire(holder);
                    continue;
                }

                // 数据已删除（或推算不出新位置）：留在原处播删除过渡。
                holder.SetTemplate(holder.TemplateId, -1, -1, holder.RecyclerView);
                holder.SetLayoutPosition(holder.Snapshot.Layout);
                SinkBelowVisible(holder, ref floor);
                Start(holder, ItemAnimationKind.Remove, Invert(holder), transition.Endpoint, transition.Duration, 0f,
                    transition.Ease, transition.Curve, true);
            }
        }

        /// <summary>
        /// 幽灵项沉到所有可见项之下，补位、入场的项从它上面滑过，不会被半透明的退场项盖住。
        /// uGUI 按兄弟顺序绘制，而实例的兄弟顺序只取决于池的出入栈历史，所以必须显式摆放。
        /// 只沉到最低的可见项处，不越过 content 下的模板、装饰等节点。
        /// 底线 <paramref name="floor"/> 每次提交最多算一次（O(k)）；新幽灵插在底线处，可见项随之整体后移，底线依然成立。
        /// </summary>
        private void SinkBelowVisible(ViewHolder ghost, ref int floor)
        {
            if (floor < 0)
            {
                floor = int.MaxValue;
                int visibleCount = provider.VisibleCount;
                for (int i = 0; i < visibleCount; i++)
                {
                    ViewHolder holder = provider.GetVisibleViewHolder(i);
                    if (holder != null)
                    {
                        floor = Mathf.Min(floor, holder.RectTransform.GetSiblingIndex());
                    }
                }
            }

            RectTransform rect = ghost.RectTransform;
            if (rect.GetSiblingIndex() > floor)
            {
                rect.SetSiblingIndex(floor);
            }
        }

        /// <summary>
        /// FLIP 的 Invert：把快照里的屏幕态换算成当前布局下的运动层状态，从这里回到静止态就是"从旧位置滑到新位置"。
        /// 屏幕位置 = 布局位置 + 偏移，屏幕缩放 = 效果缩放 × 运动缩放；旋转与透明只在运动层，原样继承。
        /// </summary>
        private static MotionState Invert(ViewHolder holder)
        {
            ItemSnapshot snapshot = holder.Snapshot;
            Vector3 shift = snapshot.Layout - holder.LayoutPosition;
            MotionState state = snapshot.Motion;
            state.Offset += new Vector2(shift.x, shift.y);
            float effect = holder.EffectScale;
            if (snapshot.EffectScale != effect && effect != 0f)
            {
                state.Scale *= snapshot.EffectScale / effect;
            }

            return state;
        }

        /// <summary>
        /// scrap 里不再需要的项：结束动画后入池。
        /// </summary>
        private void Retire(ViewHolder holder)
        {
            Detach(holder);
            provider.Recycle(holder);
        }

        /// <summary>
        /// 视觉滚动（经滚动回调的拖拽、惯性、跳转等）：幽灵项不在可见列表里，没人给它们布局，跟着内容一起平移。
        /// </summary>
        public void FollowScroll(float position)
        {
            float delta = position - observedScroll;
            observedScroll = position;
            if (ghostCount == 0 || delta == 0f)
            {
                return;
            }

            Vector3 move = provider.LayoutManager.ScrollRenderDelta(delta);
            for (int i = 0; i < count; i++)
            {
                if (motions[i].Ghost)
                {
                    ViewHolder holder = motions[i].Holder;
                    holder.SetLayoutPosition(holder.LayoutPosition + move);
                }
            }
        }

        /// <summary>
        /// 补偿写入（锚点恢复、夹取、Loop 重锚）不是视觉滚动：只同步基准，幽灵项留在原处，与补位后的存活项在屏幕上保持一致。
        /// </summary>
        public void SyncScroll()
        {
            observedScroll = provider.LayoutManager.ScrollPosition;
        }

        #endregion

        #region 挂起请求

        /// <summary>
        /// 重建被推迟时登记入场请求，由下一次 flush 的重建消费。
        /// </summary>
        public void RequestAppear()
        {
            pendingAppear = true;
        }

        public void RecordChange(in StructureChange change)
        {
            pendingChange = StructureChange.Merge(pendingChange, change);
        }

        /// <summary>
        /// 已有挂起变化时把本次变化并入（挂起记录的索引因此始终准确）并返回 true：本次不单独播放，交给 flush 的重建统一播放。
        /// </summary>
        public bool MergeIntoPending(in StructureChange change)
        {
            if (pendingChange.Kind == StructureChangeKind.None)
            {
                return false;
            }

            RecordChange(change);
            return true;
        }

        /// <summary>
        /// 挂起请求与 RecyclerView 的挂起重建同生同灭：重建被取消（Reset）或被消费时一并清掉，绝不留到下一次无关的刷新。
        /// </summary>
        public void ClearPending()
        {
            pendingAppear = false;
            pendingChange = default;
        }

        #endregion

        #region 运动

        private void StartReflow(ViewHolder holder, ItemAnimationKind kind, in MotionState from, bool ghost)
        {
            Start(holder, kind, from, MotionState.Identity, settings.ReflowDuration, 0f, settings.ReflowEase,
                settings.ReflowCurve, ghost);
        }

        /// <summary>
        /// 调度的唯一实现：替换该项正在播的运动，从 <paramref name="from"/> 走到 <paramref name="to"/>。
        /// 起点态当帧写入（相当于 CSS 的 fill-mode: backwards），延迟中的项不会先以终态露出一帧。
        /// 无时长无延迟时直接落到终态；幽灵项（<paramref name="ghost"/>）调用方保证有时长，结束后回收。
        /// </summary>
        private void Start(ViewHolder holder, ItemAnimationKind kind, in MotionState from, in MotionState to,
            float duration, float delay, UITransitionEase ease, AnimationCurve curve, bool ghost = false)
        {
            if (duration <= 0f && delay <= 0f)
            {
                Land(holder, to);
                holder.NotifyItemAnimation(kind, 1f);
                return;
            }

            Interrupt(holder);
            if (count == motions.Length)
            {
                Array.Resize(ref motions, count * 2);
            }

            int slot = count++;
            holder.MotionSlot = slot;
            motions[slot] = new Motion
            {
                Holder = holder,
                From = from,
                To = to,
                Start = double.NaN,
                Delay = delay,
                Duration = duration,
                Curve = UITransitionEasing.ResolveCurve(ease, curve),
                Ease = ease,
                Channels = MotionState.Diff(from, to),
                Kind = kind,
                Ghost = ghost
            };

            if (ghost)
            {
                ghostCount++;
                holder.SetGhost(true);
            }

            holder.SetMotion(from, MotionState.Diff(holder.Motion, from));
            holder.NotifyItemAnimation(kind, 0f);
        }

        /// <returns>是否有"全部动画结束"待通知（见 <see cref="ConsumeCompletion"/>）。</returns>
        public bool Tick(double now)
        {
            if (count == 0)
            {
                return ConsumeCompletion();
            }

            using (TickMarker.Auto())
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    if (i >= count)
                    {
                        // 回调里完成了别的运动，数组已收缩。
                        continue;
                    }

                    ref Motion motion = ref motions[i];
                    if (double.IsNaN(motion.Start))
                    {
                        // 懒启动：在界面真正开始推进的那一帧起算，inactive 期间调度的动画不会被"跳过"。
                        motion.Start = now;
                    }

                    double elapsed = now - motion.Start - motion.Delay;
                    if (elapsed < 0d)
                    {
                        continue;
                    }

                    if (elapsed >= motion.Duration)
                    {
                        Finish(i);
                        continue;
                    }

                    float eased = UITransitionEasing.Evaluate(motion.Ease, motion.Curve, (float)(elapsed / motion.Duration));
                    ViewHolder holder = motion.Holder;
                    ItemAnimationKind kind = motion.Kind;
                    holder.SetMotion(MotionState.LerpUnclamped(motion.From, motion.To, eased), motion.Channels);
                    holder.NotifyItemAnimation(kind, eased);
                }
            }

            return ConsumeCompletion();
        }

        /// <summary>
        /// holder 不再代表原来的数据（回收或改绑）：运动直接完成，并退出当前批次。
        /// </summary>
        public void Detach(ViewHolder holder)
        {
            holder.BatchStamp = 0;
            if (holder.MotionSlot >= 0)
            {
                Finish(holder.MotionSlot);
            }
        }

        /// <summary>
        /// 所有运动立即到终态，幽灵项回池。"全部结束"不在这里通知，由调用方在安全点消费（<see cref="ConsumeCompletion"/>）。
        /// </summary>
        public void CompleteAll()
        {
            for (int i = count - 1; i >= 0; i--)
            {
                if (i < count)
                {
                    Finish(i);
                }
            }
        }

        /// <summary>
        /// 取消正在播的运动，直接落到 <paramref name="state"/>。
        /// </summary>
        private void Land(ViewHolder holder, in MotionState state)
        {
            Interrupt(holder);
            holder.SetMotion(state, MotionState.Diff(holder.Motion, state));
        }

        /// <summary>
        /// 摘掉正在播的运动但不写终态（被新运动替换、幽灵项复活）。每段运动的通知都以进度 1 收尾，子类驱动的内部节点不会停在半途。
        /// </summary>
        private void Interrupt(ViewHolder holder)
        {
            int slot = holder.MotionSlot;
            if (slot < 0)
            {
                return;
            }

            ItemAnimationKind kind = motions[slot].Kind;
            RemoveAt(slot);
            holder.NotifyItemAnimation(kind, 1f);
        }

        /// <summary>
        /// 正常结束：精确写回终态并通知进度 1；幽灵项通知后回收，入池复位会清掉三层与幽灵态，终态不必再写。
        /// 先移出数组再回调，回调里再调度/完成也看到一致的状态。
        /// </summary>
        private void Finish(int slot)
        {
            ViewHolder holder = motions[slot].Holder;
            ItemAnimationKind kind = motions[slot].Kind;
            MotionState to = motions[slot].To;
            bool ghost = motions[slot].Ghost;
            RemoveAt(slot);
            if (!ghost)
            {
                holder.SetMotion(to, MotionState.Diff(holder.Motion, to));
            }

            holder.NotifyItemAnimation(kind, 1f);
            if (ghost)
            {
                provider.Recycle(holder);
            }
        }

        /// <summary>
        /// 移出运动数组的唯一实现（swap-remove），幽灵计数随之维护。
        /// </summary>
        private void RemoveAt(int slot)
        {
            if (motions[slot].Ghost)
            {
                ghostCount--;
            }

            motions[slot].Holder.MotionSlot = -1;
            int last = --count;
            if (slot != last)
            {
                motions[slot] = motions[last];
                motions[slot].Holder.MotionSlot = slot;
            }

            motions[last] = default;
            if (count == 0)
            {
                completionPending = true;
            }
        }

        /// <returns>
        /// 是否有"全部动画结束"待通知（运动数归零过、且此刻没有新运动）。只在安全点调用：
        /// <see cref="Tick"/> 与 RecyclerView.CompleteItemAnimations，换数据途中完成的留到下一次 Tick。
        /// </returns>
        public bool ConsumeCompletion()
        {
            if (!completionPending || count > 0)
            {
                return false;
            }

            completionPending = false;
            return true;
        }

        #endregion

        private ItemAnimationOverride OverrideOf(int templateId)
        {
            return (uint)templateId < (uint)overrides.Length ? overrides[templateId] : null;
        }

        private static int NextSerial(int serial)
        {
            return serial == int.MaxValue ? 1 : serial + 1;
        }

        private static int FloorDiv(int value, int divisor)
        {
            int quotient = value / divisor;
            return value < 0 && quotient * divisor != value ? quotient - 1 : quotient;
        }

        /// <summary>
        /// 确定性整数哈希映射到 [0, 1)：同一数据索引每次重播得到同样的抖动，不用 Random。
        /// </summary>
        private static float Hash01(int value)
        {
            unchecked
            {
                uint hash = (uint)value * 0x9E3779B1u;
                hash ^= hash >> 16;
                hash *= 0x85EBCA6Bu;
                hash ^= hash >> 13;
                return (hash >> 8) * (1f / 16777216f);
            }
        }

        private struct Motion
        {
            public ViewHolder Holder;
            public MotionState From;
            public MotionState To;

            /// <summary>
            /// NaN 表示尚未被第一次 Tick 计时（懒启动）。
            /// </summary>
            public double Start;

            public float Delay;
            public float Duration;

            /// <summary>
            /// 调度时由 ResolveCurve 解析过，逐帧不再判断。
            /// </summary>
            public AnimationCurve Curve;

            public UITransitionEase Ease;

            /// <summary>
            /// From 与 To 不同的通道，调度时算一次，逐帧只写这些。
            /// </summary>
            public MotionChannels Channels;

            public ItemAnimationKind Kind;

            /// <summary>
            /// 幽灵项：不在可见列表里，跟随视觉滚动，结束后回收。
            /// </summary>
            public bool Ghost;
        }
    }

    internal enum StructureChangeKind
    {
        None = 0,
        Insert = 1,
        Remove = 2,
        Resize = 3,
        Unknown = 4
    }

    /// <summary>
    /// 一次数据结构变化，动画只靠它推算索引，从不遍历数据源。挂起或嵌套期间的多次变化合并成一条：
    /// 落在已有插入段内或紧邻其后的插入仍合并为一段插入，其余组合一律退化为 Unknown（只按身份补位）。
    /// </summary>
    internal struct StructureChange
    {
        public StructureChangeKind Kind;
        public int Index;
        public int Count;

        public static readonly StructureChange Unknown = new StructureChange { Kind = StructureChangeKind.Unknown };

        public static StructureChange Inserted(int index, int count)
        {
            return new StructureChange { Kind = StructureChangeKind.Insert, Index = index, Count = count };
        }

        public static StructureChange Removed(int index, int count)
        {
            return new StructureChange { Kind = StructureChangeKind.Remove, Index = index, Count = count };
        }

        public static StructureChange Resized(int index, int count)
        {
            return new StructureChange { Kind = StructureChangeKind.Resize, Index = index, Count = count };
        }

        public static StructureChange Merge(in StructureChange pending, in StructureChange next)
        {
            if (pending.Kind == StructureChangeKind.None)
            {
                return next;
            }

            if (pending.Kind == StructureChangeKind.Insert && next.Kind == StructureChangeKind.Insert &&
                next.Index >= pending.Index && next.Index <= pending.Index + pending.Count)
            {
                return Inserted(pending.Index, pending.Count + next.Count);
            }

            return Unknown;
        }

        /// <summary>
        /// 变化前的数据索引在变化后的位置；数据已删除或推算不出（Unknown）时为 -1。
        /// </summary>
        public int NewIndexOf(int oldIndex)
        {
            if (oldIndex < 0)
            {
                return -1;
            }

            switch (Kind)
            {
                case StructureChangeKind.Insert:
                    return oldIndex < Index ? oldIndex : oldIndex + Count;
                case StructureChangeKind.Remove:
                    return oldIndex < Index ? oldIndex : oldIndex < Index + Count ? -1 : oldIndex - Count;
                case StructureChangeKind.Resize:
                    return oldIndex;
                default:
                    return -1;
            }
        }

        /// <summary>
        /// 变化后的数据索引在变化点的哪一侧：0 之前，1 插入段/改高段内，2 之后；Unknown 为 -1。
        /// 每组一项时，同一侧（0 或 2）的项整体平移同样的距离。
        /// </summary>
        public int RegionOf(int newIndex)
        {
            if (Kind == StructureChangeKind.None || Kind == StructureChangeKind.Unknown)
            {
                return -1;
            }

            if (newIndex < Index)
            {
                return 0;
            }

            return Kind != StructureChangeKind.Remove && newIndex < Index + Count ? 1 : 2;
        }
    }
}
