using System.Windows;
using DockerDiagram.Models;

namespace DockerDiagram.Views;

public partial class DockerSynchronizationReviewWindow : Window
{
    public DockerSynchronizationReviewWindow(DiagramSyncPlan plan)
    {
        InitializeComponent();
        DataContext = plan;
        ApplyButton.Visibility = plan.CanApply ? Visibility.Visible : Visibility.Collapsed;
        if (!plan.HasChanges)
            ApplyButton.Content = "확인";
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
