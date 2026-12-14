using System;
using System.Collections.Generic;
using System.Reflection;
using AlicizaX.UI.Runtime;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AlicizaX.UI.NavigationTests
{
    public enum HarnessLayout
    {
        Linear = 0,
        Grid = 1,
        Chat = 2,
        Page = 3,
        Circle = 4
    }

    public enum HarnessEffect
    {
        TopDown = 0,
        SlideFromLeft = 1,
        GridStagger = 2
    }

    public sealed class HarnessData : IMeasuredViewData
    {
        public int Id;
        public float Length;

        /// <summary>
        /// 绑定时直接赋值的标签：在创建数据时生成，绑定热路径不拼字符串。
        /// </summary>
        public string Label;

        public bool TryGetItemLength(out float length)
        {
            length = Length;
            return Length > 0f;
        }
    }

    public sealed class HarnessItem : ViewHolder<HarnessData>
    {
        private static readonly Color[] Palette =
        {
            new Color(0.32f, 0.56f, 0.91f), new Color(0.40f, 0.75f, 0.55f), new Color(0.94f, 0.66f, 0.30f),
            new Color(0.85f, 0.42f, 0.48f), new Color(0.62f, 0.48f, 0.86f), new Color(0.35f, 0.72f, 0.80f)
        };

        [SerializeField] private Image background;
        [SerializeField] private Text label;

        internal void Wire(Image image, Text text)
        {
            background = image;
            label = text;
        }

        protected override void OnBind(HarnessData data, int index)
        {
            background.color = Palette[data.Id % Palette.Length];
            label.text = data.Label;
            if (data.Length > 0f)
            {
                RectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, data.Length);
            }
        }
    }

    /// <summary>
    /// 列表项动画的 PlayMode 测试 UI：纯代码搭出真实的 Canvas + RecyclerView（Scroller、Scrollbar、带 Image/CanvasGroup 的模板），
    /// 不依赖任何 prefab。自动化反复测试与可视 Playground 共用同一份搭建、随机操作与不变式检查。
    /// </summary>
    public sealed class RecyclerAnimationHarness : IDisposable
    {
        private static readonly FieldInfo PoolField =
            typeof(ViewProvider).GetField("pool", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo PendingDirtyField =
            typeof(RecyclerView).GetField("pendingDirty", BindingFlags.Instance | BindingFlags.NonPublic);

        private static Font builtinFont;

        private readonly GameObject ownedCanvas;
        private readonly GameObject ownedEventSystem;
        private readonly PointerEventData pointer;
        private readonly List<ViewHolder> holderBuffer = new List<ViewHolder>(64);
        private readonly HashSet<ViewHolder> visibleBuffer = new HashSet<ViewHolder>();
        private readonly HashSet<int> dataIndexBuffer = new HashSet<int>();
        private HarnessData lastRemoved;
        private int lastRemovedIndex;
        private int nextId;
        private bool dragging;

        private RecyclerAnimationHarness(HarnessLayout layout, RectTransform parent)
        {
            Layout = layout;
            if (EventSystem.current == null)
            {
                ownedEventSystem = new GameObject("harness-event-system", typeof(EventSystem));
            }

            if (parent == null)
            {
                ownedCanvas = new GameObject("harness-canvas", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
                ownedCanvas.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                parent = (RectTransform)ownedCanvas.transform;
            }

            pointer = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
            Build(parent);
        }

        public HarnessLayout Layout { get; }

        public GameObject Root { get; private set; }

        public RecyclerView View { get; private set; }

        public Scroller Scroller { get; private set; }

        public UGList<HarnessData> List { get; private set; }

        public RectTransform Content { get; private set; }

        internal ViewHolderPool Pool => (ViewHolderPool)PoolField.GetValue(View.ViewProvider);

        /// <summary>
        /// 有挂起的刷新（AfterSettle 推迟中）时可见项按设计仍显示旧数据，数据索引类不变式要等 flush 之后才成立。
        /// </summary>
        public bool HasDeferredRefresh => Convert.ToInt32(PendingDirtyField.GetValue(View)) != 0;

        public int InitialCount => Layout switch
        {
            HarnessLayout.Grid => 120,
            HarnessLayout.Chat => 60,
            HarnessLayout.Page => 8,
            HarnessLayout.Circle => 12,
            _ => 100
        };

        public static RecyclerAnimationHarness Create(HarnessLayout layout, RectTransform parent = null)
        {
            return new RecyclerAnimationHarness(layout, parent);
        }

        public static ItemTransition EffectTransition(HarnessEffect effect)
        {
            return effect switch
            {
                HarnessEffect.TopDown => new ItemTransition
                    { Duration = 0.30f, Ease = UITransitionEase.OutCubic, Offset = new Vector2(0f, 16f), Fade = 1f },
                HarnessEffect.SlideFromLeft => new ItemTransition
                    { Duration = 0.35f, Ease = UITransitionEase.OutCubic, Offset = new Vector2(-80f, 0f), Fade = 1f },
                _ => new ItemTransition
                    { Duration = 0.32f, Ease = UITransitionEase.OutCubic, Offset = new Vector2(0f, -24f), Fade = 1f, ScaleDelta = -0.04f }
            };
        }

        public static ItemStagger EffectStagger(HarnessEffect effect)
        {
            return effect switch
            {
                HarnessEffect.TopDown => new ItemStagger { LineInterval = 0.05f, MaxSpread = 0.6f },
                HarnessEffect.SlideFromLeft => new ItemStagger { LineInterval = 0.04f, MaxSpread = 0.6f },
                _ => new ItemStagger { LineInterval = 0.06f, CrossInterval = 0.02f, Jitter = 0.03f, MaxSpread = 0.6f }
            };
        }

        public void ApplyEffect(HarnessEffect effect)
        {
            ItemAnimationSettings settings = View.ItemAnimation;
            settings.Appear = EffectTransition(effect);
            settings.Stagger = EffectStagger(effect);
        }

        public List<HarnessData> NewData(int count)
        {
            var data = new List<HarnessData>(count);
            for (int i = 0; i < count; i++)
            {
                data.Add(NewItem());
            }

            return data;
        }

        public HarnessData NewItem()
        {
            int id = nextId++;
            return new HarnessData
            {
                Id = id,
                Label = id.ToString(),
                // 聊天配置是变长项：长度按 id 确定性取值，重放种子时布局完全一致。
                Length = Layout == HarnessLayout.Chat ? 40f + (id * 37 % 5) * 20f : 0f
            };
        }

        #region 搭建

        private void Build(RectTransform parent)
        {
            Root = new GameObject("harness-" + Layout, typeof(RectTransform));
            Root.SetActive(false);
            var rootRect = (RectTransform)Root.transform;
            rootRect.SetParent(parent, false);
            rootRect.sizeDelta = ListSize();
            Root.AddComponent<Image>().color = new Color(0.12f, 0.13f, 0.16f, 1f);
            Root.AddComponent<RectMask2D>();

            Content = new GameObject("content", typeof(RectTransform)).GetComponent<RectTransform>();
            Content.SetParent(rootRect, false);
            Content.anchorMin = Vector2.zero;
            Content.anchorMax = Vector2.one;
            Content.sizeDelta = Vector2.zero;

            View = Root.AddComponent<RecyclerView>();
            Scroller = Layout == HarnessLayout.Circle ? Root.AddComponent<CircleScroller>() : Root.AddComponent<Scroller>();
            LayoutManager layoutManager = CreateLayoutManager();

            Set("content", Content);
            Set("layoutManager", layoutManager);
            Set("scroller", Scroller);
            Set("templates", new ViewHolder[] { CreateTemplate() });
            Set("direction", Layout == HarnessLayout.Page ? Direction.Horizontal : Direction.Vertical);
            Set("spacing", Layout switch
            {
                HarnessLayout.Grid => new Vector2(6f, 6f),
                HarnessLayout.Page => new Vector2(30f, 0f),
                HarnessLayout.Circle => Vector2.zero,
                _ => new Vector2(0f, 6f)
            });
            Set("padding", new Vector2(8f, 8f));
            Set("snap", Layout == HarnessLayout.Page);
            if (Layout == HarnessLayout.Linear || Layout == HarnessLayout.Chat)
            {
                Set("scrollbar", CreateScrollbar(rootRect));
                Set("scrollbarVisibility", ScrollbarVisibility.WhenScrollable);
            }

            ItemAnimationSettings settings = View.ItemAnimation;
            settings.Enabled = true;
            settings.Triggers = ItemAnimationTriggers.Insert | ItemAnimationTriggers.ScrollIn |
                                ItemAnimationTriggers.Reflow | ItemAnimationTriggers.Remove;
            ApplyEffect(Layout == HarnessLayout.Grid ? HarnessEffect.GridStagger : HarnessEffect.SlideFromLeft);

            Root.SetActive(true);
            List = new UGList<HarnessData>(View);
            if (Layout == HarnessLayout.Chat)
            {
                View.StickToEnd();
            }
        }

        private Vector2 ListSize()
        {
            return Layout switch
            {
                HarnessLayout.Page => new Vector2(360f, 240f),
                HarnessLayout.Circle => new Vector2(400f, 400f),
                _ => new Vector2(360f, 480f)
            };
        }

        private Vector2 ItemSize()
        {
            return Layout switch
            {
                HarnessLayout.Grid => new Vector2(110f, 72f),
                HarnessLayout.Page => new Vector2(300f, 200f),
                HarnessLayout.Circle => new Vector2(56f, 56f),
                _ => new Vector2(330f, 52f)
            };
        }

        private LayoutManager CreateLayoutManager()
        {
            switch (Layout)
            {
                case HarnessLayout.Grid:
                {
                    var grid = new GridLayoutManager();
                    typeof(GridLayoutManager).GetField("cellCount", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(grid, 3);
                    return grid;
                }
                case HarnessLayout.Chat:
                    return new LinearLayoutManager { VariableItemLength = true };
                case HarnessLayout.Page:
                    return new PageLayoutManager();
                case HarnessLayout.Circle:
                    return new CircleLayoutManager();
                default:
                    return new LinearLayoutManager();
            }
        }

        private HarnessItem CreateTemplate()
        {
            var templateObject = new GameObject("item-template", typeof(RectTransform), typeof(CanvasGroup));
            var rect = (RectTransform)templateObject.transform;
            rect.SetParent(Content, false);
            rect.sizeDelta = ItemSize();
            Image image = templateObject.AddComponent<Image>();

            var labelObject = new GameObject("label", typeof(RectTransform));
            var labelRect = (RectTransform)labelObject.transform;
            labelRect.SetParent(rect, false);
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.sizeDelta = Vector2.zero;
            Text text = labelObject.AddComponent<Text>();
            text.font = BuiltinFont();
            text.fontSize = 20;
            text.alignment = TextAnchor.MiddleCenter;
            text.color = Color.white;
            text.raycastTarget = false;

            HarnessItem item = templateObject.AddComponent<HarnessItem>();
            item.Wire(image, text);
            templateObject.SetActive(false);
            return item;
        }

        private static Scrollbar CreateScrollbar(RectTransform listRect)
        {
            var barObject = new GameObject("scrollbar", typeof(RectTransform), typeof(Image), typeof(Scrollbar), typeof(ScrollbarEx));
            var barRect = (RectTransform)barObject.transform;
            barRect.SetParent(listRect, false);
            barRect.anchorMin = new Vector2(1f, 0f);
            barRect.anchorMax = Vector2.one;
            barRect.pivot = new Vector2(1f, 0.5f);
            barRect.sizeDelta = new Vector2(10f, 0f);
            barObject.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.08f);

            var areaRect = new GameObject("sliding-area", typeof(RectTransform)).GetComponent<RectTransform>();
            areaRect.SetParent(barRect, false);
            areaRect.anchorMin = Vector2.zero;
            areaRect.anchorMax = Vector2.one;
            areaRect.sizeDelta = Vector2.zero;

            var handleObject = new GameObject("handle", typeof(RectTransform), typeof(Image));
            var handleRect = (RectTransform)handleObject.transform;
            handleRect.SetParent(areaRect, false);
            handleRect.sizeDelta = Vector2.zero;
            handleObject.GetComponent<Image>().color = new Color(1f, 1f, 1f, 0.45f);

            Scrollbar scrollbar = barObject.GetComponent<Scrollbar>();
            scrollbar.handleRect = handleRect;
            scrollbar.targetGraphic = handleObject.GetComponent<Image>();
            return scrollbar;
        }

        private static Font BuiltinFont()
        {
            if (builtinFont == null)
            {
                builtinFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            }

            return builtinFont;
        }

        private void Set(string field, object value)
        {
            typeof(RecyclerView).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(View, value);
        }

        #endregion

        #region 操作

        /// <summary>
        /// 跨帧的拖拽：未在拖拽时先 BeginDrag；end 为 true 时松手进入惯性/回弹。
        /// </summary>
        public void DragStep(float pixels, bool end)
        {
            if (!dragging)
            {
                dragging = true;
                Scroller.OnBeginDrag(pointer);
            }

            pointer.delta = Layout == HarnessLayout.Page ? new Vector2(-pixels, 0f) : new Vector2(0f, pixels);
            Scroller.OnDrag(pointer);
            if (end)
            {
                EndDrag();
            }
        }

        public void EndDrag()
        {
            if (!dragging)
            {
                return;
            }

            dragging = false;
            Scroller.OnEndDrag(pointer);
        }

        public void SetActive(bool active)
        {
            Root.SetActive(active);
        }

        /// <summary>
        /// 删除并记住被删的数据，供 <see cref="UndoRemove"/> 使用。
        /// </summary>
        public void RemoveAt(int index)
        {
            lastRemoved = List.GetItem(index);
            lastRemovedIndex = index;
            List.RemoveAt(index);
        }

        /// <summary>
        /// 把最近删除的数据插回原位：仍在退场的幽灵项应被认领复活，而不是同时出现两份。
        /// </summary>
        public bool UndoRemove()
        {
            if (lastRemoved == null)
            {
                return false;
            }

            List.Insert(Mathf.Min(lastRemovedIndex, List.DataCount), lastRemoved);
            lastRemoved = null;
            return true;
        }

        /// <summary>
        /// 随机执行一步操作并返回描述。自动化模糊测试与 Playground 的"自动模糊"共用这一份操作表。
        /// </summary>
        public string ApplyRandomOp(System.Random random)
        {
            int count = List.DataCount;
            int op = random.Next(17);
            // 数量保持在合理区间：过多偏向删除，过少偏向添加。
            if (count > InitialCount * 2 && op <= 2) op = 3;
            if (count < 3 && op >= 3 && op <= 5) op = 0;

            switch (op)
            {
                case 0:
                    List.Add(NewItem());
                    return "Add";
                case 1:
                {
                    int index = random.Next(count + 1);
                    List.Insert(index, NewItem());
                    return "Insert " + index;
                }
                case 2:
                {
                    int index = random.Next(count + 1);
                    int span = 1 + random.Next(4);
                    List.InsertRange(index, NewData(span));
                    return "InsertRange " + index + " x" + span;
                }
                case 3:
                {
                    int index = random.Next(count);
                    RemoveAt(index);
                    return "RemoveAt " + index;
                }
                case 4:
                {
                    int index = random.Next(count);
                    int span = Mathf.Min(1 + random.Next(4), count - index);
                    List.RemoveRange(index, span);
                    return "RemoveRange " + index + " x" + span;
                }
                case 5:
                {
                    int from = random.Next(count);
                    int to = random.Next(count);
                    List.Move(from, to);
                    return "Move " + from + "->" + to;
                }
                case 6:
                {
                    bool ascending = random.Next(2) == 0;
                    List.Sort(ascending ? (Comparison<HarnessData>)((a, b) => a.Id.CompareTo(b.Id)) : (a, b) => b.Id.CompareTo(a.Id));
                    return ascending ? "Sort asc" : "Sort desc";
                }
                case 7:
                {
                    if (count == 0) return "RefreshItem skipped";
                    int index = random.Next(count);
                    if (Layout == HarnessLayout.Chat)
                    {
                        List.GetItem(index).Length = 40f + random.Next(5) * 20f;
                    }

                    List.RefreshItem(index, true);
                    return "RefreshItem " + index;
                }
                case 8:
                case 9:
                {
                    float pixels = (random.Next(2) == 0 ? -1f : 1f) * (20f + random.Next(120));
                    bool end = random.Next(3) == 0;
                    DragStep(pixels, end);
                    return "Drag " + pixels + (end ? " end" : string.Empty);
                }
                case 10:
                {
                    EndDrag();
                    float target = (float)random.NextDouble() * Scroller.MaxPosition;
                    Scroller.ScrollToDuration(target, 0.2f + (float)random.NextDouble() * 0.4f);
                    return "Fling " + target;
                }
                case 11:
                    List.PlayAppear();
                    return "PlayAppear";
                case 12:
                    SetActive(false);
                    SetActive(true);
                    return "Disable+Enable";
                case 13:
                    View.RefreshMode = View.RefreshMode == ListRefreshMode.Immediate ? ListRefreshMode.AfterSettle : ListRefreshMode.Immediate;
                    return "RefreshMode " + View.RefreshMode;
                case 14:
                {
                    int size = Mathf.Max(3, InitialCount / 2 + random.Next(InitialCount));
                    List.SetData(NewData(size), random.Next(2) == 0 ? ListScrollPolicy.ResetScroll : ListScrollPolicy.KeepAnchor, ListAppear.Play);
                    return "SetData+Play " + size;
                }
                case 16:
                    return UndoRemove() ? "UndoRemove" : "UndoRemove skipped";
                default:
                {
                    EndDrag();
                    if (count == 0) return "ScrollToIndex skipped";
                    int index = random.Next(count);
                    List.ScrollToIndex(index);
                    return "ScrollToIndex " + index;
                }
            }
        }

        #endregion

        #region 不变式

        /// <summary>
        /// 每帧都必须成立的不变式，违反时返回描述，否则返回 null。
        /// 合成与池的不变式任何时刻都成立；数据索引的不变式在没有挂起刷新时成立。
        /// 运动层的移除路径要么写回终态（完成），要么立即接上新运动或落到终态（替换、复活），所以"没有运动槽位"就必须是静止态：
        /// 可见项卡在透明、偏移或缩放上，会在出现的那一帧被抓住，不必等到结算。
        /// 幽灵项（场上激活却不在可见列表里的实例）必须在运动中、不可交互、合成正确，且数量与幽灵计数一致。
        /// </summary>
        public string FindFrameViolation()
        {
            ViewProvider provider = View.ViewProvider;
            dataIndexBuffer.Clear();
            visibleBuffer.Clear();
            int count = List.DataCount;
            bool checkData = !HasDeferredRefresh;
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                visibleBuffer.Add(holder);
                if (!holder.gameObject.activeSelf)
                {
                    return "可见项未激活：" + Describe(holder);
                }

                string composition = FindCompositionViolation(holder);
                if (composition != null)
                {
                    return composition;
                }

                if (holder.MotionSlot < 0 && !IsMotionAtRest(holder))
                {
                    return "没有运动却不在静止态：" + Describe(holder);
                }

                CanvasGroup group = holder.GetComponent<CanvasGroup>();
                if (group != null && (!group.interactable || !group.blocksRaycasts))
                {
                    return "可见项不可交互：" + Describe(holder);
                }

                if (checkData && (uint)holder.DataIndex >= (uint)count)
                {
                    return "数据索引越界（数量 " + count + "）：" + Describe(holder) + "\n" + DescribeVisible();
                }

                if (checkData && !dataIndexBuffer.Add(holder.DataIndex))
                {
                    return "数据索引 " + holder.DataIndex + " 同时被两个可见项持有\n" + DescribeVisible();
                }
            }

            ViewHolderPool pool = Pool;
            int active = 0;
            for (int templateId = 0; templateId < pool.TemplateCapacity; templateId++)
            {
                active += pool.GetActiveCount(templateId);
            }

            int ghosts = View.ItemGhostCount;
            if (active != provider.VisibleCount + ghosts)
            {
                return "池活跃数 " + active + " ≠ 可见数 " + provider.VisibleCount + " + 幽灵数 " + ghosts;
            }

            holderBuffer.Clear();
            Content.GetComponentsInChildren(true, holderBuffer);
            int ghostInstances = 0;
            for (int i = 0; i < holderBuffer.Count; i++)
            {
                ViewHolder holder = holderBuffer[i];
                if (!holder.gameObject.activeSelf)
                {
                    if (holder.TemplateId >= 0 || holder.MotionSlot >= 0 || !IsIdentity(holder))
                    {
                        return "池内实例 " + holder.name + " 的表现态不是恒等";
                    }

                    continue;
                }

                if (visibleBuffer.Contains(holder))
                {
                    continue;
                }

                ghostInstances++;
                if (holder.MotionSlot < 0)
                {
                    return "幽灵项没有运动（不会被回收）：" + Describe(holder);
                }

                CanvasGroup group = holder.GetComponent<CanvasGroup>();
                if (group != null && (group.interactable || group.blocksRaycasts))
                {
                    return "幽灵项仍可交互：" + Describe(holder);
                }

                string composition = FindCompositionViolation(holder);
                if (composition != null)
                {
                    return "幽灵项" + composition;
                }
            }

            if (ghostInstances != ghosts)
            {
                return "场上幽灵实例 " + ghostInstances + " ≠ 幽灵计数 " + ghosts;
            }

            return null;
        }

        /// <summary>
        /// Transform 必须是三层的合成：位置 = 布局 + 偏移，缩放 = 效果 × 运动，旋转与透明 = 运动。
        /// </summary>
        private static string FindCompositionViolation(ViewHolder holder)
        {
            MotionState motion = holder.Motion;
            Vector3 expected = holder.LayoutPosition + (Vector3)motion.Offset;
            if ((holder.RectTransform.anchoredPosition3D - expected).sqrMagnitude > 1e-4f)
            {
                return "位置 ≠ 布局 + 偏移：" + Describe(holder);
            }

            if (Mathf.Abs(holder.RectTransform.localScale.x - holder.EffectScale * motion.Scale) > 1e-4f)
            {
                return "缩放 ≠ 效果 × 运动：" + Describe(holder);
            }

            // 旋转经四元数存储，读回欧拉角有换算误差，按 0.01° 容差比较。
            if (Mathf.Abs(Mathf.DeltaAngle(holder.RectTransform.localEulerAngles.z, motion.Rotation)) > 1e-2f)
            {
                return "旋转 ≠ 运动：" + Describe(holder);
            }

            // 回弹缓动下运动层 alpha 可以越界，CanvasGroup 自行夹取（见 MotionState.LerpUnclamped）。
            CanvasGroup group = holder.GetComponent<CanvasGroup>();
            if (group != null && group.alpha != Mathf.Clamp01(motion.Alpha))
            {
                return "透明 ≠ 运动：" + Describe(holder);
            }

            return null;
        }

        /// <summary>
        /// 动画结算后必须成立的不变式。
        /// </summary>
        public string FindSettleViolation()
        {
            if (View.IsItemAnimating)
            {
                return "仍有动画在运行";
            }

            ViewProvider provider = View.ViewProvider;
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                if (holder.MotionSlot >= 0 || !IsMotionAtRest(holder))
                {
                    return "未回到静止态：" + Describe(holder);
                }
            }

            // Transform 与布局层/效果层的合成由每帧不变式按读回容差校验。
            return FindFrameViolation();
        }

        /// <summary>
        /// 静止态按模型精确判断：运动层恰为恒等，旋转与透明恰为终值（这两个通道只由运动层写，读回无换算误差）。
        /// 位置不在这里比：RectTransform 读回 anchoredPosition 要经锚点参考点换算，数百像素处会差 1 ULP（约 1.5e-5），
        /// 只能按容差比较，那一项由 <see cref="FindFrameViolation"/> 负责。
        /// </summary>
        private static bool IsMotionAtRest(ViewHolder holder)
        {
            MotionState motion = holder.Motion;
            CanvasGroup group = holder.GetComponent<CanvasGroup>();
            return motion.Offset.x == 0f && motion.Offset.y == 0f && motion.Scale == 1f && motion.Rotation == 0f && motion.Alpha == 1f &&
                   holder.RectTransform.localRotation == Quaternion.identity && (group == null || group.alpha == 1f);
        }

        private static string Describe(ViewHolder holder)
        {
            RectTransform rect = holder.RectTransform;
            MotionState motion = holder.Motion;
            CanvasGroup group = holder.GetComponent<CanvasGroup>();
            return "holder[" + holder.Index + "→" + holder.DataIndex + "] pos " + rect.anchoredPosition3D.ToString("F2") +
                   " layout " + holder.LayoutPosition.ToString("F2") + " scale " + rect.localScale.x.ToString("F4") +
                   " effect " + holder.EffectScale.ToString("F4") + " rot " + rect.localEulerAngles.z.ToString("F2") +
                   " alpha " + (group != null ? group.alpha.ToString("F3") : "-") + " motion{" + motion.Offset.ToString("F2") +
                   " s" + motion.Scale.ToString("F4") + " r" + motion.Rotation.ToString("F2") + " a" + motion.Alpha.ToString("F3") +
                   "} slot " + holder.MotionSlot;
        }

        private string DescribeVisible()
        {
            ViewProvider provider = View.ViewProvider;
            var text = new System.Text.StringBuilder("可见 [layout→data]：");
            for (int i = 0; i < provider.VisibleCount; i++)
            {
                ViewHolder holder = provider.GetVisibleViewHolder(i);
                text.Append(holder.Index).Append('→').Append(holder.DataIndex).Append(' ');
            }

            return text.ToString();
        }

        /// <summary>
        /// 池内实例：三层模型精确复位，Transform 读回按容差（理由见 <see cref="IsMotionAtRest"/>），
        /// 幽灵期间关掉的交互已恢复（Harness 模板编写时两者都开）。
        /// </summary>
        private static bool IsIdentity(ViewHolder holder)
        {
            RectTransform rect = holder.RectTransform;
            CanvasGroup group = holder.GetComponent<CanvasGroup>();
            return IsMotionAtRest(holder) && holder.LayoutPosition == Vector3.zero && holder.EffectScale == 1f &&
                   rect.anchoredPosition3D.sqrMagnitude <= 1e-4f && rect.localScale == Vector3.one &&
                   (group == null || group.interactable && group.blocksRaycasts);
        }

        #endregion

        public void Dispose()
        {
            if (ownedCanvas != null)
            {
                Object.Destroy(ownedCanvas);
            }
            else if (Root != null)
            {
                Object.Destroy(Root);
            }

            if (ownedEventSystem != null)
            {
                Object.Destroy(ownedEventSystem);
            }
        }
    }
}
