namespace AlicizaX.UI
{
    public interface IAdapter
    {
        int GetItemCount();

        int GetRealCount();

        /// <summary>
        /// 数据版本号。每次数据或绑定内容变化都自增，用于让按数据派生的缓存（如变长偏移表）失效。
        /// </summary>
        int DataRevision { get; }

        int GetTemplateId(int index);

        /// <summary>
        /// 第 index 项的数据身份（通常就是数据对象本身），null 表示不可识别。
        /// 结构变化（移动、排序、增删）后列表按身份认出"还是那条数据"，复用实例并从旧位置滑过去。
        /// </summary>
        object GetItemIdentity(int index);

        bool TryGetDeclaredLength(int index, out float length);

        void OnBindViewHolder(ViewHolder viewHolder, int index);

        void SetChoiceIndex(int index);

        void NotifyDataChanged();
    }
}
