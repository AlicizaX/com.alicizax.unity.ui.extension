using System;
using UnityEngine;
using UnityEngine.EventSystems;

namespace AlicizaX.UI
{
    [System.Serializable]
    public class CircleLayoutManager : LayoutManager
    {
        [SerializeField]
        private CircleDirection circleDirection = CircleDirection.Positive;
        /// <summary>
        /// 手动角度间隔；&lt;=0 时按 itemCount 自动均分 360°。
        /// </summary>
        [SerializeField]
        private float intervalAngle = 0f;
        [SerializeField]
        private int maxVisibleItemCount = 32;

        [SerializeField]
        private float initialAngle;

        private float radius;
        private float resolvedIntervalAngle;

        public override bool UsesVirtualLayoutRange => true;

        /// <summary>
        /// 位置是旋转角度而不是沿轴平移，幽灵项无法跟随，结构变化保持瞬时。
        /// </summary>
        public override bool SupportsStructureAnimations => false;

        public CircleLayoutManager()
        {
        }

        public override Vector2 CalculateContentSize()
        {
            int itemCount = adapter != null ? adapter.GetItemCount() : 0;
            if (itemCount <= 0)
            {
                radius = 0f;
                resolvedIntervalAngle = 0f;
                return viewportSize;
            }

            Vector2 size = viewProvider.CalculateViewSize(0);
            radius = (Mathf.Min(viewportSize.x, viewportSize.y) - Mathf.Min(size.x, size.y)) / 2f - Mathf.Max(padding.x, padding.y);
            resolvedIntervalAngle = intervalAngle > 0f ? intervalAngle : 360f / itemCount;

            return viewportSize;
        }

        public override Vector2 CalculateContentOffset()
        {
            return Vector2.zero;
        }

        protected override Vector3 GetRenderPosition(int index, ViewHolder viewHolder)
        {
            return CalculatePosition(index);
        }

        public override Vector2 CalculatePosition(int index)
        {
            float angle = index * resolvedIntervalAngle;
            angle = circleDirection == CircleDirection.Positive ? angle : -angle;
            angle += initialAngle + ScrollPosition;
            float radian = angle * (Mathf.PI / 180f);
            float x = radius * Mathf.Sin(radian);
            float y = radius * Mathf.Cos(radian);

            return new Vector2(x, y);
        }

        public override int GetStartIndex()
        {
            GetVisibleWindow(out int start, out _);
            return start;
        }

        public override int GetEndIndex()
        {
            GetVisibleWindow(out _, out int end);
            return end;
        }

        public override float IndexToPosition(int index)
        {
            if (Mathf.Approximately(resolvedIntervalAngle, 0f))
            {
                return 0f;
            }

            float position = index * resolvedIntervalAngle;
            return circleDirection == CircleDirection.Positive ? -position : position;
        }

        public override int PositionToIndex(float position)
        {
            if (Mathf.Approximately(resolvedIntervalAngle, 0f))
            {
                return 0;
            }

            int index = Mathf.RoundToInt(position / resolvedIntervalAngle);
            return circleDirection == CircleDirection.Positive ? -index : index;
        }

        public override float GetItemStartPosition(int index)
        {
            return IndexToPosition(index);
        }

        public override float GetItemLength(int index)
        {
            return Mathf.Abs(resolvedIntervalAngle);
        }

        /// <summary>
        /// 位置是旋转角度，没有视口轴可对齐：任何对齐方式都把目标转到索引位（前位）。
        /// </summary>
        public override float GetAlignedPosition(int index, ScrollAlignment alignment)
        {
            return IndexToPosition(index);
        }

        /// <summary>
        /// 首尾相接，沿主轴恒环绕；交叉轴与线性布局一样交给 Selectable.navigation 离开列表。
        /// </summary>
        public override NavigationMoveResult FindNavigationTarget(
            int dataIndex, MoveDirection moveDirection, int count, bool wrap, Predicate<int> isFocusable, out int target)
        {
            return base.FindNavigationTarget(dataIndex, moveDirection, count, true, isFocusable, out target);
        }

        public override int GetSnapIndex(float position)
        {
            if (adapter == null || adapter.GetItemCount() <= 0)
            {
                return 0;
            }

            return PositionToIndex(position);
        }

        public override int GetDataIndex(int layoutIndex)
        {
            int itemCount = adapter != null ? adapter.GetItemCount() : 0;
            return itemCount > 0 ? WrapIndex(layoutIndex, itemCount) : layoutIndex;
        }

        /// <summary>
        /// 连续角度上每转一圈都有一个副本，取最靠近 nearPosition 的那个。
        /// </summary>
        public override int GetLayoutIndex(int dataIndex, float nearPosition)
        {
            int itemCount = adapter != null ? adapter.GetItemCount() : 0;
            if (itemCount <= 0)
            {
                return dataIndex;
            }

            return GetNearestWrappedLayoutIndex(WrapIndex(dataIndex, itemCount), PositionToIndex(nearPosition), itemCount);
        }

        public override void ApplyScrollEffect()
        {
            int visibleCount = viewProvider.VisibleCount;
            for (int i = 0; i < visibleCount; i++)
            {
                ViewHolder viewHolder = viewProvider.GetVisibleViewHolder(i);
                if (viewHolder == null)
                {
                    continue;
                }

                float angle = viewHolder.Index * resolvedIntervalAngle + initialAngle;
                angle = circleDirection == CircleDirection.Positive ? angle + ScrollPosition : angle - ScrollPosition;
                float delta = (angle - initialAngle) % 360;
                delta = delta < 0 ? delta + 360 : delta;
                delta = delta > 180 ? 360 - delta : delta;
                float step = Mathf.Max(resolvedIntervalAngle, 0.0001f);
                float scale = delta < step ? (1.4f - delta / step) : 1;
                scale = Mathf.Max(scale, 1);

                viewHolder.SetEffectScale(scale);
            }
        }

        private void GetVisibleWindow(out int start, out int end)
        {
            int itemCount = adapter != null ? adapter.GetItemCount() : 0;
            if (itemCount <= 0)
            {
                start = 0;
                end = -1;
                return;
            }

            int visibleCount = Mathf.Min(itemCount, Mathf.Max(1, maxVisibleItemCount));
            int centerIndex = PositionToIndex(ScrollPosition);
            start = centerIndex - visibleCount / 2;
            end = start + visibleCount - 1;
        }
    }

    public enum CircleDirection
    {
        Positive,
        Negative
    }
}
