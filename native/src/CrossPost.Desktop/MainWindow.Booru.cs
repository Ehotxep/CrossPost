using System.Windows;
using System.Windows.Controls;
using CrossPost.Core;

namespace CrossPost.Desktop;

public partial class MainWindow
{
    private readonly List<string> _booruImageTags = [];
    private bool _loadingBooruTags;

    private void LoadBooruImageTags(Draft draft)
    {
        _siteTags = draft.SiteTags;
        _beforePaste = null;
        _scores.Clear();
        _booruImageTags.Clear();
        _booruImageTags.AddRange(Enumerable.Range(0, draft.Images.Length).Select(draft.BooruTagsFor));
    }

    private void UpdateBooruImageTagInput()
    {
        if (BooruImageTagsInput is null || ImageList is null) return;
        var index = ImageList.SelectedIndex;
        BooruTagPanel.Visibility = Visible(Feature("tags") && index >= 0 && Reviews(CurrentDraft).Length > 0);
        RefreshTagCount();
        _loadingBooruTags = true;
        try { BooruImageTagsInput.Text = index >= 0 && index < _booruImageTags.Count ? _booruImageTags[index] : ""; }
        finally { _loadingBooruTags = false; }
    }

    private void BooruImageTagsChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingBooruTags || !_loaded || ImageList.SelectedIndex < 0) return;
        while (_booruImageTags.Count < _images.Count) _booruImageTags.Add("");
        _booruImageTags[ImageList.SelectedIndex] = BooruImageTagsInput.Text;
        if (TagsView.IsVisible) RenderTags();
        else RefreshTagCount();
        _draftTimer.Stop();
        _draftTimer.Start();
    }
}
