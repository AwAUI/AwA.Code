namespace AwA.Code.Desktop.Localization;

internal sealed partial class WorkbenchCatalog
{
    static partial void AddCoreMiscMessages(Dictionary<string, (string, string)> map)
    {
        // LocalWorkspaceHierarchyAnalyzer type-hierarchy relation badges / external item detail
        map.Add("core.misc.hierarchy.implementsInterface", ("Implements", "实现接口"));
        map.Add("core.misc.hierarchy.extendsBaseClass", ("Extends", "继承基类"));
        map.Add("core.misc.hierarchy.externalType", ("External type", "外部类型"));
        map.Add("core.misc.hierarchy.externalBase", ("External base/interface", "外部基类/接口"));
        map.Add("core.misc.hierarchy.extendsOrImplements", ("Extends/Implements", "继承/实现"));
    }
}
