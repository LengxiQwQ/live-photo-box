using System.Linq;
using System.Threading.Tasks;
using LivePhotoBox.Services.Editor;

namespace LivePhotoBox.Services;

internal static class FrameInsertionOrderDialog
{
    public static async Task<string[]?> ShowAsync(string[] paths)
    {
        if (paths is null || paths.Length == 0)
            return null;

        var ordered = await AvaloniaEditorDialogService.Instance
            .ShowFrameInsertionOrderDialogAsync(paths)
            .ConfigureAwait(false);
        return ordered?.ToArray();
    }
}
