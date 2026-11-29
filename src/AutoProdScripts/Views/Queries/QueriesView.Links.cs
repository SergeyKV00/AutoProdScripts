namespace AutoProdScripts.Views.Queries;

/// <summary>Связанные скрипты (<see cref="LinksPanel"/>): у вкладки скрипта и у каждой открытой цепочки.</summary>
public partial class QueriesView
{
    private void InitializeLinks()
    {
        ScriptLinks.OpenRequested += OpenScript;
        ScriptLinks.TitleChanged += title => LinksTab.Header = title;
    }

    private void RefreshLinks()
    {
        foreach (var chain in OpenChains)
            chain.RefreshLinks();
        if (_active is { IsChain: false } doc)
            ScriptLinks.Show(doc.ScriptId);
    }
}
