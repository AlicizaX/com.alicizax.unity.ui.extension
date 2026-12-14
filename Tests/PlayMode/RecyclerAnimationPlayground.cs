using System;
using System.Collections.Generic;
using AlicizaX.UI.Runtime;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

namespace AlicizaX.UI.NavigationTests
{
    /// <summary>
    /// 列表项动画的手动可视测试（RecyclerAnimationPlayground.unity）：左侧控制面板，右侧是 <see cref="RecyclerAnimationHarness"/> 搭出的真实列表。
    /// 每帧检查与自动化测试相同的不变式；"自动模糊"逐帧执行随机操作，违反时停下并显示种子与最近操作，便于用测试复现。
    /// </summary>
    public sealed class RecyclerAnimationPlayground : MonoBehaviour
    {
        private const int FuzzStepsPerSeed = 500;
        private const int HistoryLength = 20;
        private const float StatusInterval = 0.2f;

        [SerializeField] private HarnessLayout layout = HarnessLayout.Linear;
        [SerializeField] private HarnessEffect effect = HarnessEffect.SlideFromLeft;
        [SerializeField] private int seed = 11;

        private readonly Queue<string> history = new Queue<string>(HistoryLength);
        private readonly System.Random manualRandom = new System.Random(1);
        private RecyclerAnimationHarness harness;
        private RectTransform stage;
        private Text status;
        private Text layoutLabel;
        private Text effectLabel;
        private Text insertLabel;
        private Text scrollInLabel;
        private Text reflowLabel;
        private Text removeLabel;
        private Text fuzzLabel;
        private Text timeLabel;
        private System.Random fuzzRandom;
        private bool fuzzing;
        private int fuzzStep;
        private string violation;
        private float nextStatusTime;

        private void Awake()
        {
            if (Camera.main == null)
            {
                var cameraObject = new GameObject("camera", typeof(Camera)) { tag = "MainCamera" };
                Camera camera = cameraObject.GetComponent<Camera>();
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = new Color(0.07f, 0.08f, 0.1f);
            }

            if (EventSystem.current == null)
            {
                new GameObject("event-system", typeof(EventSystem), typeof(InputSystemUIInputModule));
            }

            var canvasObject = new GameObject("playground-canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            canvasObject.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvasObject.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 1f;
            BuildPanel((RectTransform)canvasObject.transform);
            Rebuild();
        }

        private void OnDestroy()
        {
            harness?.Dispose();
            Time.timeScale = 1f;
        }

        private void Update()
        {
            if (harness == null)
            {
                return;
            }

            if (fuzzing)
            {
                FuzzStep();
            }
            else if (violation == null)
            {
                violation = harness.FindFrameViolation();
            }

            if (Time.unscaledTime >= nextStatusTime)
            {
                nextStatusTime = Time.unscaledTime + StatusInterval;
                RefreshStatus();
            }
        }

        #region 面板

        private void BuildPanel(RectTransform canvas)
        {
            var panel = new GameObject("panel", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup)).GetComponent<RectTransform>();
            panel.SetParent(canvas, false);
            panel.anchorMin = Vector2.zero;
            panel.anchorMax = new Vector2(0f, 1f);
            panel.pivot = new Vector2(0f, 0.5f);
            panel.sizeDelta = new Vector2(300f, 0f);
            panel.GetComponent<Image>().color = new Color(0.15f, 0.16f, 0.2f);
            var group = panel.GetComponent<VerticalLayoutGroup>();
            group.padding = new RectOffset(12, 12, 12, 12);
            group.spacing = 4f;
            group.childControlWidth = true;
            group.childControlHeight = true;
            group.childForceExpandWidth = true;
            group.childForceExpandHeight = false;

            // 按钮按名字可被 editor.input click 按层级路径点击（playground-canvas/panel/<名字>），便于自动化目视验收。
            layoutLabel = AddButton(panel, "Layout", () =>
            {
                layout = Next(layout);
                Rebuild();
            });
            effectLabel = AddButton(panel, "Effect", () =>
            {
                effect = Next(effect);
                harness.ApplyEffect(effect);
                harness.List.PlayAppear();
            });
            AddButton(panel, "SetData", () => harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.ResetScroll, ListAppear.Play))
                .text = "SetData + Play";
            AddButton(panel, "PlayAppear", () => harness.List.PlayAppear()).text = "PlayAppear（重播可见项）";
            AddButton(panel, "Insert", InsertNearTop).text = "Insert";
            AddButton(panel, "Remove", RemoveNearTop).text = "Remove";
            AddButton(panel, "UndoRemove", () => harness.UndoRemove()).text = "撤销删除";
            AddButton(panel, "Move", MoveNearTop).text = "Move";
            AddButton(panel, "Sort", () => harness.List.Sort((a, b) => b.Id.CompareTo(a.Id))).text = "Sort（按 Id 倒序）";
            AddButton(panel, "Fling", () => harness.Scroller.ScrollToDuration(
                harness.Scroller.Position < harness.Scroller.MaxPosition * 0.5f ? harness.Scroller.MaxPosition : 0f, 0.6f)).text = "Fling";
            insertLabel = AddButton(panel, "InsertTrigger", () => ToggleTrigger(ItemAnimationTriggers.Insert));
            scrollInLabel = AddButton(panel, "ScrollInTrigger", () => ToggleTrigger(ItemAnimationTriggers.ScrollIn));
            reflowLabel = AddButton(panel, "ReflowTrigger", () => ToggleTrigger(ItemAnimationTriggers.Reflow));
            removeLabel = AddButton(panel, "RemoveTrigger", () => ToggleTrigger(ItemAnimationTriggers.Remove));
            timeLabel = AddButton(panel, "TimeScale", CycleTimeScale);
            fuzzLabel = AddButton(panel, "Fuzz", ToggleFuzz);
            status = AddStatus(panel);
            status.alignment = TextAnchor.UpperLeft;

            stage = new GameObject("stage", typeof(RectTransform)).GetComponent<RectTransform>();
            stage.SetParent(canvas, false);
            stage.anchorMin = Vector2.zero;
            stage.anchorMax = Vector2.one;
            stage.offsetMin = new Vector2(300f, 0f);
            stage.offsetMax = Vector2.zero;
        }

        private static Text AddButton(RectTransform panel, string name, UnityAction onClick)
        {
            GameObject buttonObject = DefaultControls.CreateButton(new DefaultControls.Resources());
            buttonObject.name = name;
            buttonObject.transform.SetParent(panel, false);
            buttonObject.AddComponent<LayoutElement>().preferredHeight = 28f;
            buttonObject.GetComponent<Button>().onClick.AddListener(onClick);
            return buttonObject.GetComponentInChildren<Text>();
        }

        /// <summary>
        /// 状态栏占满按钮下方的剩余高度：16 个按钮在 720 参考高度下放不下固定高度的状态栏。
        /// </summary>
        private static Text AddStatus(RectTransform panel)
        {
            GameObject labelObject = DefaultControls.CreateText(new DefaultControls.Resources());
            labelObject.transform.SetParent(panel, false);
            labelObject.AddComponent<LayoutElement>().flexibleHeight = 1f;
            var text = labelObject.GetComponent<Text>();
            text.color = new Color(0.85f, 0.87f, 0.9f);
            text.fontSize = 13;
            return text;
        }

        private void RefreshLabels()
        {
            ItemAnimationTriggers triggers = harness.View.ItemAnimation.Triggers;
            layoutLabel.text = "布局：" + layout;
            effectLabel.text = "效果：" + effect;
            insertLabel.text = "Insert 触发：" + ((triggers & ItemAnimationTriggers.Insert) != 0 ? "开" : "关");
            scrollInLabel.text = "ScrollIn 触发：" + ((triggers & ItemAnimationTriggers.ScrollIn) != 0 ? "开" : "关");
            reflowLabel.text = "Reflow 触发：" + ((triggers & ItemAnimationTriggers.Reflow) != 0 ? "开" : "关");
            removeLabel.text = "Remove 触发：" + ((triggers & ItemAnimationTriggers.Remove) != 0 ? "开" : "关");
            fuzzLabel.text = fuzzing ? "停止自动模糊" : "开始自动模糊（种子 " + seed + "）";
            timeLabel.text = "时间缩放 ×" + Time.timeScale.ToString("0.##") + "（点击切换慢放）";
        }

        private void RefreshStatus()
        {
            ViewHolderPool pool = harness.Pool;
            status.text =
                "数据 " + harness.List.DataCount + "  可见 " + harness.View.ViewProvider.VisibleCount + "  幽灵 " + harness.View.ItemGhostCount +
                "\n动画中：" + (harness.View.IsItemAnimating ? "是" : "否") +
                "\n池 miss " + pool.MissCount + "  destroy " + pool.DestroyCount +
                (fuzzing ? "\n模糊：种子 " + seed + " 第 " + fuzzStep + " 步" : string.Empty) +
                (violation == null ? "\n不变式：通过" : "\n<color=#ff6b6b>不变式违反：" + violation + "</color>\n最近操作：\n" + string.Join("\n", history));
        }

        #endregion

        #region 操作

        private void Rebuild()
        {
            harness?.Dispose();
            harness = RecyclerAnimationHarness.Create(layout, stage);
            harness.View.ItemAnimation.UseUnscaledTime = false;
            harness.ApplyEffect(effect);
            harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.ResetScroll, ListAppear.Play);
            violation = null;
            history.Clear();
            RefreshLabels();
        }

        private int TopIndex()
        {
            return harness.List.TryGetVisibleRange(out int start, out _) ? start : 0;
        }

        private void InsertNearTop()
        {
            int index = Mathf.Min(TopIndex() + 1, harness.List.DataCount);
            harness.List.Insert(index, harness.NewItem());
        }

        private void RemoveNearTop()
        {
            int index = TopIndex() + 1;
            if (index < harness.List.DataCount)
            {
                harness.RemoveAt(index);
            }
        }

        private void MoveNearTop()
        {
            int count = harness.List.DataCount;
            if (count > 2)
            {
                harness.List.Move(TopIndex(), Mathf.Min(TopIndex() + 1 + manualRandom.Next(3), count - 1));
            }
        }

        /// <summary>
        /// 慢放档位：×1 → ×0.25 → ×0.05 → ×1。动画按缩放时间推进（UseUnscaledTime = false），慢放即可逐帧观察。
        /// </summary>
        private void CycleTimeScale()
        {
            Time.timeScale = Time.timeScale > 0.5f ? 0.25f : Time.timeScale > 0.1f ? 0.05f : 1f;
            RefreshLabels();
        }

        private void ToggleTrigger(ItemAnimationTriggers trigger)
        {
            harness.View.ItemAnimation.Triggers ^= trigger;
            RefreshLabels();
        }

        private void ToggleFuzz()
        {
            fuzzing = !fuzzing;
            if (fuzzing)
            {
                StartSeed();
            }
            else
            {
                harness.EndDrag();
            }

            RefreshLabels();
        }

        private void StartSeed()
        {
            fuzzRandom = new System.Random(seed);
            fuzzStep = 0;
            violation = null;
            history.Clear();
            harness.View.RefreshMode = ListRefreshMode.Immediate;
            harness.List.SetData(harness.NewData(harness.InitialCount), ListScrollPolicy.ResetScroll, ListAppear.Play);
        }

        /// <summary>
        /// 先查上一帧 LateUpdate 之后的状态，再执行一步并查操作当帧的状态。
        /// </summary>
        private void FuzzStep()
        {
            violation = harness.FindFrameViolation();
            if (violation == null)
            {
                if (history.Count == HistoryLength)
                {
                    history.Dequeue();
                }

                history.Enqueue(fuzzStep + ": " + harness.ApplyRandomOp(fuzzRandom));
                violation = harness.FindFrameViolation();
            }

            if (violation != null)
            {
                fuzzing = false;
                harness.EndDrag();
                Debug.LogError("RecyclerAnimationPlayground 布局 " + layout + " 种子 " + seed + " 第 " + fuzzStep + " 步：" + violation +
                               "\n最近操作：\n" + string.Join("\n", history));
                RefreshLabels();
                return;
            }

            if (++fuzzStep >= FuzzStepsPerSeed)
            {
                seed++;
                StartSeed();
                RefreshLabels();
            }
        }

        private static T Next<T>(T value) where T : struct, Enum
        {
            var values = (T[])Enum.GetValues(typeof(T));
            return values[(Array.IndexOf(values, value) + 1) % values.Length];
        }

        #endregion
    }
}
