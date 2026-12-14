using AlicizaX.UI.Runtime;
using UnityEngine;

namespace AlicizaX.UI
{
    /// <summary>
    /// 挂在列表项模板根节点上，为该模板替换列表级的入场与删除过渡（例如分组头与普通项不同）。
    /// 只在绑定列表时按模板解析一次，运行期按模板下标直取，不做 GetComponent。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ItemAnimationOverride : MonoBehaviour
    {
        [SerializeField]
        private ItemTransition appear = new ItemTransition
        {
            Duration = 0.3f,
            Ease = UITransitionEase.OutCubic,
            Fade = 1f
        };

        [SerializeField]
        private ItemTransition remove = new ItemTransition
        {
            Duration = 0.2f,
            Ease = UITransitionEase.OutCubic,
            Fade = 1f
        };

        public ItemTransition Appear
        {
            get => appear;
            set => appear = value;
        }

        public ItemTransition Remove
        {
            get => remove;
            set => remove = value;
        }
    }
}
