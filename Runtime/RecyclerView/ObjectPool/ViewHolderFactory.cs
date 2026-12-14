using Cysharp.Text;
using UnityEngine;

namespace AlicizaX.UI
{
    /// <summary>
    /// 列表项实例的创建、回收与复位。池只负责"何时"调用这里，不重复实现实例化细节。
    /// </summary>
    internal sealed class ViewHolderFactory
    {
        private readonly ViewHolder[] templates;
        private readonly Transform parent;
        private readonly ItemAnimator animator;
        private readonly bool[] canvasGroupWarned;

        public ViewHolderFactory(ViewHolder[] templates, Transform parent, ItemAnimator animator)
        {
            this.templates = templates;
            this.parent = parent;
            this.animator = animator;
            canvasGroupWarned = new bool[templates.Length];
        }

        public ViewHolder Create(int templateId)
        {
            ViewHolder source = templates[templateId];
            if (source == null)
            {
                return null;
            }

            ViewHolder holder = Object.Instantiate(source, parent);
            // CanvasGroup 只在实例化（池预热）时准备，动画热路径永远不会 AddComponent。
            // 运行时补上后每个模板只报一次，提示在模板上预先挂好。
            if (holder.CacheCanvasGroup(animator.RequiresCanvasGroup(templateId)) && !canvasGroupWarned[templateId])
            {
                canvasGroupWarned[templateId] = true;
                Log.Warning(ZString.Format(
                    "RecyclerView template '{0}' has no CanvasGroup on its root but its item animations need one (fade, reflow or remove); one was added at runtime. Add it to the template.",
                    source.name));
            }

            holder.ResetPresentation();
            return holder;
        }

        public void Destroy(ViewHolder holder)
        {
            // 编辑器预览与 EditMode 测试里 Object.Destroy 非法，会打错误日志且不销毁。
            if (Application.isPlaying)
            {
                Object.Destroy(holder.gameObject);
            }
            else
            {
                Object.DestroyImmediate(holder.gameObject);
            }
        }

        /// <summary>
        /// 入池前的复位。所有入池路径都经过这里（含预热），因此池内实例的后置状态只有一种。
        /// </summary>
        public void Reset(ViewHolder holder)
        {
            holder.ResetPresentation();
            holder.SetPooledVisible(false);
        }
    }
}
