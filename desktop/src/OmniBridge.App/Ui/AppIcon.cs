using System.Reflection;

namespace OmniBridge.App.Ui;

internal static class AppIcon
{
    public static Icon Load(Size? size = null)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("OmniBridge.App.OmniBridge.ico");
            if (stream == null) return (Icon)SystemIcons.Application.Clone();
            return size.HasValue ? new Icon(stream, size.Value) : new Icon(stream);
        }
        catch
        {
            return (Icon)SystemIcons.Application.Clone();
        }
    }
}
