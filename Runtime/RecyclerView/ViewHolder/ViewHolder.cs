using System;
using Cysharp.Text;
using UnityEngine;

namespace AlicizaX.UI
{
    /// <summary>
    /// RecyclerView 列表项视图持有者基类，负责承载单个可复用列表项的视图逻辑。
    /// </summary>
    [RequireComponent(typeof(RectTransform))]
    public abstract class ViewHolder : MonoBehaviour
    {
        private RectTransform rectTransform;
        private CanvasGroup canvasGroup;
        private bool authoredInteractable = true;
        private bool authoredBlocksRaycasts = true;
        private bool isGhost;
        private ItemPresentation presentation = ItemPresentation.Rest;
        private bool isBound;
        private bool isSelected;

        internal RectTransform RectTransform
        {
            get
            {
                if (rectTransform == null)
                {
                    rectTransform = GetComponent<RectTransform>();
                }

                return rectTransform;
            }
        }

        internal int TemplateId { get; set; } = -1;

        internal int Index { get; set; }

        internal int DataIndex { get; set; } = -1;

        internal RecyclerView RecyclerView { get; set; }

        internal uint BindingVersion { get; private set; }

        /// <summary>
        /// 在 <see cref="ItemAnimator"/> 运动数组中的槽位，-1 表示没有运动。只由 ItemAnimator 读写。
        /// </summary>
        internal int MotionSlot { get; set; } = -1;

        /// <summary>
        /// 被 <see cref="ItemAnimator"/> 当前批次收集时的批次编号，0 表示未收集。只由 ItemAnimator 读写。
        /// </summary>
        internal int BatchStamp { get; set; }

        /// <summary>
        /// 绑定时记录的数据身份（<see cref="IAdapter.GetItemIdentity"/>）。数据源在通知前就已改好，
        /// 结构事务只能靠绑定时记下的身份认出"还是那条数据"，复用实例而不是重新创建。只由 ViewProvider 写。
        /// </summary>
        internal object ItemIdentity { get; set; }

        /// <summary>
        /// 结构事务开始时的屏幕态（FLIP 的 First）。Stamp 等于当前事务编号才有效，只由 ItemAnimator 读写。
        /// </summary>
        internal ItemSnapshot Snapshot;

        /// <summary>
        /// 布局层位置。凡是"按布局读位置"的逻辑（锚点、滚动效果）都读这里而不读 Transform，
        /// 运动层的偏移因此永远不会污染布局计算。
        /// </summary>
        internal Vector3 LayoutPosition => presentation.LayoutPosition;

        internal float EffectScale => presentation.EffectScale;

        internal MotionState Motion => presentation.Motion;

        /// <summary>
        /// 当前列表项是否处于业务选中状态。
        /// </summary>
        protected bool IsSelected => isSelected;

        internal float AxisLength(Direction measureDirection)
        {
            return ItemMeasure.ReadAxisLength(RectTransform, measureDirection);
        }

        /// <summary>
        /// 一次性写入布局绑定信息，避免池/布局各写一半导致中间态。
        /// </summary>
        internal void SetTemplate(int templateId, int layoutIndex, int dataIndex, RecyclerView owner)
        {
            TemplateId = templateId;
            Index = layoutIndex;
            DataIndex = dataIndex;
            RecyclerView = owner;
        }

        internal void ShiftIndexes(int delta)
        {
            Index += delta;
            DataIndex += delta;
        }

        public void RequestResize()
        {
            RecyclerView?.MeasureBoundHolder(this);
        }

        internal void AdvanceBindingVersion()
        {
            BindingVersion = BindingVersion == uint.MaxValue ? 1u : BindingVersion + 1u;
        }

        internal void Bind(ISimpleViewData data, int index)
        {
            AdvanceBindingVersion();
            DataIndex = index;
            if (data == null || !OnBind(data, index))
            {
                Clear();
                return;
            }

            isBound = true;
        }

        internal void ApplySelection(bool selected)
        {
            if (isSelected == selected)
            {
                return;
            }

            isSelected = selected;
            OnSelectionChange(selected);
        }

        internal void SetPooledVisible(bool visible)
        {
            if (gameObject.activeSelf != visible)
            {
                gameObject.SetActive(visible);
            }
        }

        /// <summary>
        /// 布局层写入。根节点的 Transform 只经下面这组方法写：
        /// anchoredPosition3D = 布局位置 + 运动偏移；localScale = 滚动效果缩放 × 运动缩放；旋转与透明只来自运动层。
        /// </summary>
        internal void SetLayoutPosition(Vector3 position)
        {
            if (presentation.LayoutPosition.Equals(position))
            {
                return;
            }

            presentation.LayoutPosition = position;
            RectTransform.anchoredPosition3D = position + (Vector3)presentation.Motion.Offset;
        }

        /// <summary>
        /// 效果层写入（Circle/Page 随滚动位置变化的缩放）。
        /// </summary>
        internal void SetEffectScale(float scale)
        {
            if (presentation.EffectScale == scale)
            {
                return;
            }

            presentation.EffectScale = scale;
            WriteScale();
        }

        /// <summary>
        /// 运动层写入。只写 <paramref name="channels"/> 标出的通道：其余通道的值调用方保证与屏幕上一致。
        /// </summary>
        internal void SetMotion(in MotionState motion, MotionChannels channels)
        {
            presentation.Motion = motion;
            RectTransform rect = RectTransform;
            if ((channels & MotionChannels.Offset) != 0)
            {
                rect.anchoredPosition3D = presentation.LayoutPosition + (Vector3)motion.Offset;
            }

            if ((channels & MotionChannels.Scale) != 0)
            {
                WriteScale();
            }

            if ((channels & MotionChannels.Rotation) != 0)
            {
                rect.localRotation = Quaternion.Euler(0f, 0f, motion.Rotation);
            }

            if ((channels & MotionChannels.Alpha) != 0 && canvasGroup != null)
            {
                canvasGroup.alpha = motion.Alpha;
            }
        }

        /// <summary>
        /// 三层全部回到静止态，幽灵态解除。入池复位的唯一实现（经 ViewHolderFactory.Reset / Create）。
        /// </summary>
        internal void ResetPresentation()
        {
            presentation = ItemPresentation.Rest;
            RectTransform rect = RectTransform;
            rect.anchoredPosition3D = Vector3.zero;
            rect.localRotation = Quaternion.identity;
            rect.localScale = Vector3.one;
            if (canvasGroup != null)
            {
                canvasGroup.alpha = 1f;
            }

            SetGhost(false);
        }

        /// <summary>
        /// 能否成为幽灵项：要靠根节点 CanvasGroup 关掉交互与射线，没有就不能留在场上退场。
        /// </summary>
        internal bool CanBeGhost => canvasGroup != null;

        /// <summary>
        /// 幽灵项（删除中、滑出中）不在可见列表里，必须同时关掉交互与射线，点击和导航都不会落到它身上。
        /// 解除时恢复模板上原本的设置，而不是一律打开。
        /// </summary>
        internal void SetGhost(bool ghost)
        {
            if (isGhost == ghost)
            {
                return;
            }

            isGhost = ghost;
            if (canvasGroup != null)
            {
                canvasGroup.interactable = !ghost && authoredInteractable;
                canvasGroup.blocksRaycasts = !ghost && authoredBlocksRaycasts;
            }
        }

        /// <summary>
        /// 缓存根节点 CanvasGroup，<paramref name="addIfMissing"/> 时补上。只在实例化（池预热）时调用，
        /// 动画热路径因此永远不会 AddComponent。返回是否新增了组件。
        /// </summary>
        internal bool CacheCanvasGroup(bool addIfMissing)
        {
            if (canvasGroup != null)
            {
                return false;
            }

            bool added = false;
            if (!TryGetComponent(out canvasGroup))
            {
                if (!addIfMissing)
                {
                    return false;
                }

                canvasGroup = gameObject.AddComponent<CanvasGroup>();
                added = true;
            }

            authoredInteractable = canvasGroup.interactable;
            authoredBlocksRaycasts = canvasGroup.blocksRaycasts;
            return added;
        }

        internal void NotifyItemAnimation(ItemAnimationKind kind, float progress)
        {
            OnItemAnimation(kind, progress);
        }

        private void WriteScale()
        {
            float scale = presentation.EffectScale * presentation.Motion.Scale;
            RectTransform.localScale = new Vector3(scale, scale, scale);
        }

        internal void Clear()
        {
            ReleaseBinding();
            DataIndex = -1;
        }

        internal void OnRecycled()
        {
            ReleaseBinding();
            AdvanceBindingVersion();
            TemplateId = -1;
            Index = -1;
            DataIndex = -1;
            RecyclerView = null;
            // 池内实例不能拿着业务数据的引用，也不能带着上一次事务的快照。
            ItemIdentity = null;
            Snapshot = default;
        }

        private void ReleaseBinding()
        {
            ApplySelection(false);
            if (isBound)
            {
                OnClear();
            }

            isBound = false;
            ResetBindingState();
        }

        private protected abstract bool OnBind(ISimpleViewData data, int index);

        /// <summary>
        /// 将当前绑定的数据项设置为业务选中项，通常在点击或确认操作中主动调用。
        /// </summary>
        protected void SetSelect()
        {
            if (RecyclerView?.RecyclerViewAdapter == null || DataIndex < 0)
            {
                return;
            }

            RecyclerView.RecyclerViewAdapter.SetChoiceIndex(DataIndex);
        }

        /// <summary>
        /// 当当前列表项的业务选中状态发生变化时调用，可在子类中刷新选中态表现。
        /// </summary>
        /// <param name="select">是否选中。</param>
        protected virtual void OnSelectionChange(bool select)
        {
        }

        /// <summary>
        /// 当列表项被清理或回收前调用，可在子类中释放绑定数据、取消监听或重置视图状态。
        /// </summary>
        protected virtual void OnClear()
        {
        }

        /// <summary>
        /// 列表驱动的进出场动画进度（已缓动，结束时恰为 1；回弹类缓动中途可越过 1）。
        /// 根节点的位移/缩放/旋转/透明由列表合成写入，子类只能在这里驱动自己的子节点（图标弹跳、数字滚动等），
        /// 不要改根节点 Transform，也不要在这里调用列表的数据或滚动接口。调度当帧以进度 0 调用一次（可据此摆好起始态）。
        /// </summary>
        /// <param name="kind">动画类型。</param>
        /// <param name="progress">缓动后的进度。</param>
        protected virtual void OnItemAnimation(ItemAnimationKind kind, float progress)
        {
        }

        private protected virtual void ResetBindingState()
        {
        }

        /// <summary>
        /// 根节点表现的三层：布局层（位置，LayoutManager 写）、效果层（随滚动的缩放，ApplyScrollEffect 写）、
        /// 运动层（随时间的偏移/缩放/旋转/透明，ItemAnimator 写）。
        /// </summary>
        private struct ItemPresentation
        {
            public Vector3 LayoutPosition;
            public float EffectScale;
            public MotionState Motion;

            public static readonly ItemPresentation Rest = new ItemPresentation
            {
                EffectScale = 1f,
                Motion = MotionState.Identity
            };
        }
    }

    /// <summary>
    /// 运动层状态，表示相对静止态的变化量：Offset/Rotation 为 0、Scale/Alpha 为 1 即静止。
    /// </summary>
    internal struct MotionState
    {
        public Vector2 Offset;
        public float Scale;
        public float Rotation;
        public float Alpha;

        public static readonly MotionState Identity = new MotionState { Scale = 1f, Alpha = 1f };

        /// <summary>
        /// 不夹取 t：回弹类缓动的越界值要原样体现在位移与缩放上（alpha 越界由 CanvasGroup 自行夹取）。
        /// </summary>
        public static MotionState LerpUnclamped(in MotionState from, in MotionState to, float t)
        {
            return new MotionState
            {
                Offset = from.Offset + (to.Offset - from.Offset) * t,
                Scale = from.Scale + (to.Scale - from.Scale) * t,
                Rotation = from.Rotation + (to.Rotation - from.Rotation) * t,
                Alpha = from.Alpha + (to.Alpha - from.Alpha) * t
            };
        }

        /// <summary>
        /// 两个状态之间取值不同的通道。调度时算一次，逐帧只写这些通道。
        /// </summary>
        public static MotionChannels Diff(in MotionState a, in MotionState b)
        {
            MotionChannels channels = MotionChannels.None;
            if (!a.Offset.Equals(b.Offset)) channels |= MotionChannels.Offset;
            if (a.Scale != b.Scale) channels |= MotionChannels.Scale;
            if (a.Rotation != b.Rotation) channels |= MotionChannels.Rotation;
            if (a.Alpha != b.Alpha) channels |= MotionChannels.Alpha;
            return channels;
        }
    }

    [Flags]
    internal enum MotionChannels
    {
        None = 0,
        Offset = 1,
        Scale = 2,
        Rotation = 4,
        Alpha = 8
    }

    /// <summary>
    /// 结构事务开始时记下的一项：屏幕位置 = Layout + Motion.Offset，屏幕缩放 = EffectScale × Motion.Scale。
    /// 布局层与运动层分开记，补位时"布局移动了多少"与"当时还在播的偏移"才能分开算。
    /// </summary>
    internal struct ItemSnapshot
    {
        public int Stamp;

        /// <summary>
        /// 事务开始时的数据索引（变化前的索引），被挤出视口的项靠它推算新位置；复活的幽灵项为 -1。
        /// </summary>
        public int DataIndex;

        public Vector3 Layout;
        public float EffectScale;
        public MotionState Motion;
    }

    /// <summary>
    /// 带强类型数据的 RecyclerView 列表项视图持有者基类。
    /// </summary>
    /// <typeparam name="TData">当前列表项绑定的数据类型。</typeparam>
    public abstract class ViewHolder<TData> : ViewHolder where TData : class, ISimpleViewData
    {
        /// <summary>
        /// 当前绑定到该列表项的数据对象。
        /// </summary>
        protected TData CurrentData { get; private set; }

        /// <summary>
        /// 当前绑定数据在业务数据列表中的索引。结构增量只平移 DataIndex、不重绑，因此不另存一份。
        /// </summary>
        protected int CurrentIndex => DataIndex;

        /// <summary>
        /// 当前绑定版本号，可用于判断异步回调是否仍对应当前绑定数据。
        /// </summary>
        protected uint CurrentBindingVersion => BindingVersion;

        private protected sealed override bool OnBind(ISimpleViewData data, int index)
        {
            if (data is not TData typedData)
            {
#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
                ReportTypeMismatch(data);
#endif
                return false;
            }

            CurrentData = typedData;
            OnBind(typedData, index);
            return true;
        }

        /// <summary>
        /// 绑定业务数据到当前列表项视图。
        /// </summary>
        /// <param name="data">要绑定的业务数据。</param>
        /// <param name="index">数据在业务数据列表中的索引。</param>
        protected abstract void OnBind(TData data, int index);

        private protected override void ResetBindingState()
        {
            CurrentData = default;
        }

#if UNITY_EDITOR || ENABLE_PROFILER || UNITY_INCLUDE_INSTRUMENTATION
        private void ReportTypeMismatch(ISimpleViewData data)
        {
            // 一次绑定失败只报一次：类型不匹配是配置错误，不应在热路径里反复抛异常分配字符串。
            if (typeMismatchLogged)
            {
                return;
            }

            typeMismatchLogged = true;
            Log.Error(ZString.Format("RecyclerView view holder '{0}' expects data '{1}', but got '{2}'.",
                GetType().FullName,
                typeof(TData).FullName,
                data.GetType().FullName));
        }

        private bool typeMismatchLogged;
#endif
    }
}
