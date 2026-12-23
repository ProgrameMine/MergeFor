namespace MergeFor.ToolWindows;

using System.Runtime.Serialization;

/// <summary>
/// 分支候选项。用于让用户在界面上勾选目标分支。
///
/// 之所以不用 ListBox 的 SelectedItems：
/// SelectedItems 不是依赖属性，RemoteUI 下无法双向绑定到 ViewModel。
/// 因此改为每个分支项自带 IsSelected，由勾选驱动。
/// </summary>
[DataContract]
internal class BranchOption
{
    private bool _isSelected;

    [DataMember]
    public string Name { get; }

    /// <summary>
    /// 是否被选为目标分支。
    /// </summary>
    [DataMember]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            SelectionChanged?.Invoke();
        }
    }

    /// <summary>
    /// 勾选状态变化时通知上层重新计算目标分支列表。
    /// 该委托不参与序列化（RemoteUI 无法代理），因此标注为不序列化字段。
    /// </summary>
    internal Action? SelectionChanged { get; set; }

    public BranchOption(string name, bool isSelected)
    {
        Name = name;
        _isSelected = isSelected;
    }
}
