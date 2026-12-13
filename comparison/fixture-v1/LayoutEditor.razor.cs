namespace Demo;

public partial class LayoutEditor
{
    private Task SaveDraft() => Drafts.SaveAsync("new");
}
