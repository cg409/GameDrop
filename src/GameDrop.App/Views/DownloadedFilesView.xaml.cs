using System.Windows.Controls;

namespace GameDrop.App.Views
{
    /// <summary>
    /// Downloaded files library. Every command is owned by
    /// DownloadedFilesViewModel, which is this view's DataContext.
    /// </summary>
    public partial class DownloadedFilesView : UserControl
    {
        public DownloadedFilesView()
        {
            InitializeComponent();
        }
    }
}
