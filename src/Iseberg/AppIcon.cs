using Avalonia.Controls;
using Avalonia.Platform;

namespace Iseberg;

public static class AppIcon
{
    public static WindowIcon Create()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Iseberg/Assets/Iseberg.ico"));
        return new WindowIcon(stream);
    }
}
