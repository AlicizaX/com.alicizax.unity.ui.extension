using System;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AlicizaX.UI
{
    [System.Serializable]
    public abstract class LayoutManager : ILayoutManager
    {
        protected Vector2 viewportSize;

        public Vector2 ViewportSize => viewportSize;

        protected Vector2 contentSize;

        public Vector2 ContentSize => contentSize;

        /// <summary>
        /// 内容在交叉轴/主轴上的居中偏移，仅由 <see cref="GetRenderPosition"/> 使用，不对外暴露。
        /// </summary>
        protected Vector2 contentOffset;

        protected IAdapter adapter;

        public IAdapter Adapter
        {
            get => adapter;
            internal set => adapter = value;
        }

        internal ViewProvider viewProvider;

        internal virtual ViewProvider ViewProvider
        {
            get => viewProvider;
            set => viewProvider = value;
        }

        protected RectTransform cachedViewportRect;

        protected RecyclerView recyclerView;

        public virtual RecyclerView RecyclerView
        {
            get => recyclerView;
            internal set
            {
                recyclerView = value;
                cachedViewportRect = value != null ? value.GetComponent<RectTransform>() : null;
            }
        }

        protected Direction direction;

        public Direction Direction
        {
            get => direction;
            set => direction = value;
        }

        /// <summary>
        /// 内容不足一屏时是否在交叉轴上居中。
        /// </summary>
        protected bool centerCrossAxis;

        public bool CenterCrossAxis
        {
            get => centerCrossAxis;
            set => centerCrossAxis = value;
        }

        protected Vector2 spacing;

        public Vector2 Spacing
        {
            get => spacing;
            set => spacing = value;
        }

        protected Vector2 padding;

        public Vector2 Padding
        {
            get => padding;
            set => padding = value;
        }

        /// <summary>
        /// 一个布局单元包含的项数（网格的列/行数）。由具体布局派生，不再作为可变字段。
        /// </summary>
        public virtual int Unit => 1;

        public float ScrollPosition => recyclerView.GetScrollPosition();

        public virtual bool UsesVirtualLayoutRange => false;

        public virtual bool SupportsVariableItemLength => false;

        /// <summary>
        /// 当前是否真的启用了变长项。变长协议的判定只在这里定义，RecyclerView/UGList 不再各写一份。
        /// </summary>
        public virtual bool VariableItemLengthEnabled => false;

        /// <summary>
        /// 能否承载项数为真实数量虚拟倍数的适配器（循环列表）。默认不支持，布局需显式声明。
        /// </summary>
        public virtual bool SupportsVirtualItemCount => false;

        /// <summary>
        /// 能否按模板混排不同尺寸的项。
        /// </summary>
        public virtual bool SupportsMixedTemplateSizes => false;

        /// <summary>
        /// 能否播放结构动画（补位、删除、滑出）：要求渲染位置沿滚动轴随滚动值线性平移（见 <see cref="ScrollRenderDelta"/>），
        /// 幽灵项才能跟着内容走。环绕布局不满足，返回 false 时结构变化保持瞬时，入场类动画不受影响。
        /// </summary>
        public virtual bool SupportsStructureAnimations => true;

        /// <summary>
        /// 滚动值变化 <paramref name="scrollDelta"/> 时，内容在 content 坐标下的位移：各布局的渲染位置都是"项起点 − 滚动值"沿主轴映射。
        /// </summary>
        internal Vector3 ScrollRenderDelta(float scrollDelta)
        {
            return direction == Direction.Vertical
                ? new Vector3(0f, scrollDelta, 0f)
                : new Vector3(-scrollDelta, 0f, 0f);
        }

        public LayoutManager()
        {
        }

        public virtual void Release()
        {
        }

        public virtual void InvalidateItemLengths()
        {
        }

        /// <summary>
        /// 数据是"尾部追加"时调用。变长管理器可只把新增段并入索引，避免整表 O(n) 重建。
        /// </summary>
        public virtual void NotifyItemsAppended(int count)
        {
            InvalidateItemLengths();
        }

        public virtual bool ApplyMeasuredLength(int index, float length)
        {
            return false;
        }

        public void SetContentSize()
        {
            if (cachedViewportRect != null)
            {
                viewportSize = cachedViewportRect.rect.size;
            }

            contentSize = CalculateContentSize();
            contentOffset = CalculateContentOffset();
        }

        public void UpdateLayout()
        {
            if (viewProvider == null)
            {
                return;
            }

            int visibleCount = viewProvider.VisibleCount;
            for (int i = 0; i < visibleCount; i++)
            {
                ViewHolder viewHolder = viewProvider.GetVisibleViewHolder(i);
                if (viewHolder == null)
                {
                    continue;
                }

                Layout(viewHolder, viewHolder.Index);
            }
        }

        /// <summary>
        /// 布局写入的唯一入口：位置只进表现层的布局层，由 ViewHolder 与运动层合成后写 Transform。
        /// 子类只能改"位置怎么算"（<see cref="GetRenderPosition"/>），结构上无法绕过合成层。
        /// </summary>
        public void Layout(ViewHolder viewHolder, int index)
        {
            viewHolder.SetLayoutPosition(GetRenderPosition(index, viewHolder));
        }

        /// <summary>
        /// 第 index 项在 content 下的 anchoredPosition3D（以项中心为准）。
        /// </summary>
        protected virtual Vector3 GetRenderPosition(int index, ViewHolder viewHolder)
        {
            Vector2 pos = CalculatePosition(index);
            return new Vector3(pos.x - contentOffset.x, -pos.y + contentOffset.y, 0f);
        }

        /// <summary>
        /// 变长项的 <see cref="GetRenderPosition"/>：位置表记录的是项起点，要再沿主轴偏移半个项长。
        /// </summary>
        protected Vector3 GetRenderPositionFromItemStart(int index, ViewHolder viewHolder)
        {
            Vector2 pos = CalculatePosition(index);
            float itemLength = GetItemLength(index);
            if (itemLength <= 0f)
            {
                itemLength = ItemMeasure.ReadAxisLength(viewHolder.RectTransform, direction);
            }

            float axisOffset = itemLength * 0.5f;
            return direction == Direction.Vertical
                ? new Vector3(pos.x - contentOffset.x, -pos.y + contentOffset.y - axisOffset, 0f)
                : new Vector3(pos.x - contentOffset.x + axisOffset, -pos.y + contentOffset.y, 0f);
        }

        protected Vector2 VariableStartContentOffset()
        {
            return direction == Direction.Vertical
                ? new Vector2(0f, viewportSize.y * 0.5f)
                : new Vector2(viewportSize.x * 0.5f, 0f);
        }

        /// <summary>
        /// 主轴方向上的内边距。坐标空间统一包含 padding，避免 culling 与位置计算各算一套。
        /// </summary>
        protected float AxisPadding => direction == Direction.Vertical ? padding.y : padding.x;

        protected float AxisSpacing => direction == Direction.Vertical ? spacing.y : spacing.x;

        protected float AxisViewportLength => direction == Direction.Vertical ? viewportSize.y : viewportSize.x;

        public abstract Vector2 CalculateContentSize();

        public abstract Vector2 CalculatePosition(int index);

        public abstract Vector2 CalculateContentOffset();

        public abstract int GetStartIndex();

        public abstract int GetEndIndex();

        public abstract float IndexToPosition(int index);

        public abstract int PositionToIndex(float position);

        public abstract float GetItemStartPosition(int index);

        public abstract float GetItemLength(int index);

        /// <summary>
        /// 目标项按 alignment 对齐到视口时的滚动位置（未夹取）。
        /// </summary>
        public virtual float GetAlignedPosition(int index, ScrollAlignment alignment)
        {
            float itemPosition = GetItemStartPosition(index);
            float freeLength = AxisViewportLength - GetItemLength(index);
            return alignment switch
            {
                ScrollAlignment.Center => itemPosition - freeLength / 2f,
                ScrollAlignment.End => itemPosition - freeLength,
                _ => itemPosition
            };
        }

        /// <summary>
        /// 方向导航：从 dataIndex 沿 moveDirection 找下一个可聚焦的数据索引。
        /// 默认沿主轴逐项移动；交叉轴返回 <see cref="NavigationMoveResult.Boundary"/>，交给 Selectable.navigation 离开列表。
        /// </summary>
        public virtual NavigationMoveResult FindNavigationTarget(
            int dataIndex, MoveDirection moveDirection, int count, bool wrap, Predicate<int> isFocusable, out int target)
        {
            if ((moveDirection is MoveDirection.Up or MoveDirection.Down) != (direction == Direction.Vertical))
            {
                target = -1;
                return NavigationMoveResult.Boundary;
            }

            return StepToFocusable(dataIndex, ForwardSign(moveDirection), count, wrap, isFocusable, out target);
        }

        /// <summary>
        /// 沿 step 逐项寻找可聚焦项：越过首尾时按 wrap 环绕，否则为边界；环绕一圈仍找不到时消费输入但不移动。
        /// </summary>
        protected static NavigationMoveResult StepToFocusable(
            int dataIndex, int step, int count, bool wrap, Predicate<int> isFocusable, out int target)
        {
            for (int i = 1; i < count; i++)
            {
                int candidate = dataIndex + step * i;
                if ((uint)candidate >= (uint)count)
                {
                    if (!wrap)
                    {
                        target = -1;
                        return NavigationMoveResult.Boundary;
                    }

                    candidate = WrapIndex(candidate, count);
                }

                if (isFocusable(candidate))
                {
                    target = candidate;
                    return NavigationMoveResult.Moved;
                }
            }

            target = -1;
            return wrap ? NavigationMoveResult.Blocked : NavigationMoveResult.Boundary;
        }

        /// <summary>
        /// 左/上为 -1，右/下为 +1。
        /// </summary>
        protected static int ForwardSign(MoveDirection moveDirection)
        {
            return moveDirection is MoveDirection.Left or MoveDirection.Up ? -1 : 1;
        }

        public virtual int GetDataIndex(int layoutIndex)
        {
            if (adapter == null)
            {
                return layoutIndex;
            }

            int itemCount = adapter.GetItemCount();
            int realCount = adapter.GetRealCount();
            if (realCount <= 0)
            {
                return layoutIndex;
            }

            return itemCount != realCount ? WrapIndex(layoutIndex, realCount) : layoutIndex;
        }

        /// <summary>
        /// 数据项在布局中最靠近 nearPosition（滚动坐标）的副本。Loop 的虚拟区间里同一数据有多个副本，其余布局只有一个。
        /// </summary>
        public virtual int GetLayoutIndex(int dataIndex, float nearPosition)
        {
            if (adapter == null)
            {
                return dataIndex;
            }

            int itemCount = adapter.GetItemCount();
            int realCount = adapter.GetRealCount();
            if (realCount <= 0)
            {
                return dataIndex;
            }

            dataIndex = WrapIndex(dataIndex, realCount);
            return itemCount != realCount
                ? GetNearestWrappedLayoutIndex(dataIndex, PositionToIndex(nearPosition), realCount)
                : dataIndex;
        }

        public virtual int GetSnapIndex(float position)
        {
            if (adapter == null || adapter.GetItemCount() <= 0)
            {
                return 0;
            }

            return Mathf.Clamp(PositionToIndex(position), 0, adapter.GetItemCount() - 1);
        }

        /// <summary>
        /// 随滚动位置变化的效果（Circle/Page 的缩放），只写表现层的效果层。与按时间驱动的列表项动画无关。
        /// </summary>
        public virtual void ApplyScrollEffect()
        {
        }

        protected static int WrapIndex(int index, int count)
        {
            if (count <= 0)
            {
                return index;
            }

            int wrapped = index % count;
            return wrapped < 0 ? wrapped + count : wrapped;
        }

        protected static int GetNearestWrappedLayoutIndex(int dataIndex, int centerLayoutIndex, int itemCount)
        {
            if (itemCount <= 0)
            {
                return dataIndex;
            }

            int cycle = Mathf.RoundToInt((centerLayoutIndex - dataIndex) / (float)itemCount);
            int candidate = dataIndex + cycle * itemCount;
            int previous = candidate - itemCount;
            int next = candidate + itemCount;

            if (Mathf.Abs(previous - centerLayoutIndex) < Mathf.Abs(candidate - centerLayoutIndex))
            {
                candidate = previous;
            }

            if (Mathf.Abs(next - centerLayoutIndex) < Mathf.Abs(candidate - centerLayoutIndex))
            {
                candidate = next;
            }

            return candidate;
        }

        protected virtual float GetFitContentSize()
        {
            float len;
            if (direction == Direction.Vertical)
            {
                len = centerCrossAxis ? Mathf.Min(contentSize.y, viewportSize.y) : viewportSize.y;
            }
            else
            {
                len = centerCrossAxis ? Mathf.Min(contentSize.x, viewportSize.x) : viewportSize.x;
            }

            return len;
        }
    }

    public enum Direction
    {
        Vertical = 0,
        Horizontal = 1
    }

    public enum ScrollbarVisibility
    {
        AlwaysHide = 0,
        AlwaysShow = 1,
        WhenScrollable = 2
    }

    public enum ScrollMode
    {
        AlwaysDisable = 0,
        AlwaysEnable = 1,
        WhenScrollable = 2
    }
}
