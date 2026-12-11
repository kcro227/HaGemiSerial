using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;

namespace HaGemiSerial.App.Docking;

public sealed class HaGemiDockFactory : Factory
{
    public IRootDock? RootDock { get; private set; }
    public ProportionalDock? MainProportionalDock { get; private set; }
    public DocumentDock? PrimaryDocumentDock { get; private set; }

    public override IRootDock CreateLayout()
    {
        var primaryDocs = new DocumentDock
        {
            Id = "DocumentsPrimary",
            Title = "Sessions",
            IsCollapsable = false,
            CanCreateDocument = false,
            VisibleDockables = CreateList<IDockable>(),
        };

        var mainSplit = new ProportionalDock
        {
            Id = "MainProportionalDock",
            Orientation = Orientation.Horizontal,
            IsCollapsable = false,
            VisibleDockables = CreateList<IDockable>(primaryDocs),
        };

        var root = CreateRootDock();
        root.Id = "RootDock";
        root.IsCollapsable = false;
        root.ActiveDockable = mainSplit;
        root.DefaultDockable = mainSplit;
        root.VisibleDockables = CreateList<IDockable>(mainSplit);

        PrimaryDocumentDock = primaryDocs;
        MainProportionalDock = mainSplit;
        RootDock = root;
        return root;
    }

    public override void InitLayout(IDockable layout)
    {
        HostWindowLocator = new Dictionary<string, Func<IHostWindow?>>
        {
            [nameof(IDockWindow)] = () => new HostWindow(),
        };

        base.InitLayout(layout);
    }

    public void AddDocument(Document document)
    {
        if (PrimaryDocumentDock is null)
        {
            return;
        }

        AddDockable(PrimaryDocumentDock, document);
        SetActiveDockable(document);
        SetFocusedDockable(PrimaryDocumentDock, document);
    }

    public void SplitDocumentRight(Document document)
    {
        if (MainProportionalDock is null || PrimaryDocumentDock is null)
        {
            return;
        }

        var secondaryDocs = new DocumentDock
        {
            Id = $"DocumentsSplit_{Guid.NewGuid():N}",
            Title = "Split Sessions",
            IsCollapsable = true,
            CanCreateDocument = false,
            VisibleDockables = CreateList<IDockable>(document),
            ActiveDockable = document,
        };

        var splitter = new ProportionalDockSplitter
        {
            Id = $"Splitter_{Guid.NewGuid():N}",
        };

        AddDockable(MainProportionalDock, splitter);
        AddDockable(MainProportionalDock, secondaryDocs);
        SetActiveDockable(document);
        SetFocusedDockable(secondaryDocs, document);
    }
}
