using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Omi.Shell;

namespace Omi.Desktop;

/// <summary>Keeps the newest part of the conversation in view as results arrive. Presentation only.</summary>
public partial class ResultHost : UserControl
{
    public ResultHost()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Hook();
        IsVisibleChanged += (_, _) => ScrollToEnd();
    }

    private void Hook()
    {
        if (DataContext is not MainViewModel model)
        {
            return;
        }

        model.Core.Conversation.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
            {
                foreach (var item in e.NewItems.OfType<CommandViewModel>())
                {
                    item.PropertyChanged += (_, _) => ScrollToEnd();
                    item.Approvals.CollectionChanged += (_, _) => ScrollToEnd();
                    item.Files.CollectionChanged += (_, _) => ScrollToEnd();
                }
            }

            ScrollToEnd();
        };
    }

    private void ScrollToEnd()
    {
        Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () =>
            {
                if (IsVisible && ConversationList.Items.Count > 0)
                {
                    ConversationList.ScrollIntoView(ConversationList.Items[^1]);
                }
            });
    }
}