using System;
using AlicizaX.UI.Runtime;
using UnityEngine;

namespace AlicizaX.UI
{
    /// <summary>
    /// 列表项的一段过渡，字段是相对静止态的变化量。零值即恒等：<c>default</c> 就是"瞬时、不动"，
    /// 不会因结构体零初始化把列表项缩成 0 或变透明。入场类动画从这里回到静止态，删除动画从当前外观走到这里。
    /// </summary>
    [Serializable]
    public struct ItemTransition
    {
        [Tooltip("时长（秒），0 为瞬时。")]
        [Min(0f)]
        public float Duration;

        public UITransitionEase Ease;

        [Tooltip("Ease 为 Custom 时使用：横轴为 0..1 的归一化时间，纵轴为插值进度。")]
        public AnimationCurve Curve;

        [Tooltip("相对布局位置的位移（像素）。")]
        public Vector2 Offset;

        [Tooltip("淡出量：0 不改变透明度，1 完全透明。需要列表项根节点有 CanvasGroup。")]
        [Range(0f, 1f)]
        public float Fade;

        [Tooltip("缩放变化量：-0.1 即 0.9 倍。")]
        public float ScaleDelta;

        [Tooltip("绕 Z 轴旋转（度）。")]
        public float Rotation;

        /// <summary>
        /// 过渡远端（入场的起点、删除的终点）对应的运动层状态。
        /// </summary>
        internal MotionState Endpoint => new MotionState
        {
            Offset = Offset,
            Scale = 1f + ScaleDelta,
            Rotation = Rotation,
            Alpha = 1f - Fade
        };
    }

    /// <summary>
    /// 一批列表项的错峰。零值即不错峰：整批同时开始。
    /// </summary>
    [Serializable]
    public struct ItemStagger
    {
        [Tooltip("整批的起始延迟（秒）。")]
        [Min(0f)]
        public float StartDelay;

        [Tooltip("沿滚动轴相邻两行的延迟间隔（秒）。")]
        [Min(0f)]
        public float LineInterval;

        [Tooltip("同一行内相邻两列的延迟间隔（秒），网格用它做出并排但略有先后的效果。")]
        [Min(0f)]
        public float CrossInterval;

        [Tooltip("每项额外延迟的上限（秒），按数据索引确定性取值，重播时效果一致。")]
        [Min(0f)]
        public float Jitter;

        [Tooltip("一批内错峰的最大跨度（秒，不含起始延迟），超过时整批等比压缩；0 为不限。")]
        [Min(0f)]
        public float MaxSpread;

        public StaggerOrder Order;
    }

    public enum StaggerOrder
    {
        /// <summary>从首行到末行。</summary>
        Forward = 0,

        /// <summary>从末行到首行。</summary>
        Reverse = 1,

        /// <summary>从中间行向两端扩散。</summary>
        CenterOut = 2
    }

    /// <summary>
    /// 由列表事件自动触发的动画。入场（<see cref="ListAppear"/>）由代码显式触发，不在这里。
    /// </summary>
    [Flags]
    public enum ItemAnimationTriggers
    {
        None = 0,

        /// <summary>插入的数据项入场。</summary>
        Insert = 1,

        /// <summary>用户滚动（拖拽、惯性、平滑滚动、滚轮）带进视口的项入场。</summary>
        ScrollIn = 2,

        /// <summary>结构变化（增删、移动、排序、改高）后，留在屏幕上的项从旧位置滑到新位置，被挤出视口的项滑出后回收。</summary>
        Reflow = 4,

        /// <summary>被删除的项播放删除过渡后再回收。</summary>
        Remove = 8
    }

    public enum ItemAnimationKind
    {
        Appear = 0,
        Insert = 1,
        ScrollIn = 2,

        /// <summary>结构变化后从旧屏幕位置滑到新布局位置。</summary>
        Reflow = 3,

        /// <summary>被删除的项退场（幽灵项，结束后回收）。</summary>
        Remove = 4,

        /// <summary>数据仍在、但被结构变化挤出视口的项滑向新位置（幽灵项，结束后回收）。</summary>
        MoveOut = 5
    }

    /// <summary>
    /// SetData 后是否播放入场。SetData 常被当作刷新复用，所以入场必须由调用方显式要求。
    /// </summary>
    public enum ListAppear
    {
        None = 0,
        Play = 1
    }

    /// <summary>
    /// 列表级动画配置：Inspector 决定"怎么动"，代码与 <see cref="Triggers"/> 决定"何时动"。
    /// 某类模板需要不同效果时，在模板根节点挂 <see cref="ItemAnimationOverride"/>。
    /// </summary>
    [Serializable]
    public sealed class ItemAnimationSettings
    {
        [Tooltip("总开关。关闭时所有列表项动画都不播放。")]
        public bool Enabled;

        [Tooltip("入场过渡，入场、插入、滚动进入共用；补位时推算不出来处的新进项也用它。")]
        public ItemTransition Appear = new ItemTransition
        {
            Duration = 0.3f,
            Ease = UITransitionEase.OutCubic,
            Offset = new Vector2(0f, 16f),
            Fade = 1f
        };

        public ItemStagger Stagger = new ItemStagger
        {
            LineInterval = 0.05f,
            MaxSpread = 0.6f
        };

        public ItemAnimationTriggers Triggers;

        [Tooltip("删除过渡：被删除的项从当前外观走到这里，结束后回收。")]
        public ItemTransition Remove = new ItemTransition
        {
            Duration = 0.2f,
            Ease = UITransitionEase.OutCubic,
            Fade = 1f,
            ScaleDelta = -0.1f
        };

        [Tooltip("补位时长（秒）：结构变化后各项从旧位置滑到新位置。")]
        [Min(0f)]
        public float ReflowDuration = 0.25f;

        public UITransitionEase ReflowEase = UITransitionEase.OutCubic;

        [Tooltip("ReflowEase 为 Custom 时使用。")]
        public AnimationCurve ReflowCurve;

        [Tooltip("同时存在的幽灵项（删除中、滑出中的项）上限，0 为按可见项数。对象池为每个模板额外预热 max(该模板可见项数, 上限) 个实例，池吃紧时幽灵项提前退场让出实例，结构动画期间不实例化也不销毁。")]
        [Min(0)]
        public int MaxGhosts;

        [Tooltip("使用不受 Time.timeScale 影响的时间。")]
        public bool UseUnscaledTime = true;
    }
}
