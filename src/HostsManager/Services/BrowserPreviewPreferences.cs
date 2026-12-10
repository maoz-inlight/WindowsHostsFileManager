using System.Diagnostics;
using System.IO;
using HostsManager.Core;

namespace HostsManager.Services;

internal sealed class BrowserPreviewPreferences(string directory)
{
    public static BrowserPreviewPreferences Current { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HostsManager"));

    private readonly string _browserPath = Path.Combine(directory, "preview-browser.txt");
    private readonly string _flagsPath = Path.Combine(directory, "preview-flags.txt");
    private ChromiumBrowserKind? _lastSelected;
    private string? _lastUsedFlags;

    public ChromiumBrowserKind? LastSelected
    {
        get
        {
            if (_lastSelected is not null) return _lastSelected;
            if (Enum.TryParse<ChromiumBrowserKind>(Read(_browserPath)?.Trim(), out var browser)
                && Enum.IsDefined(browser))
                _lastSelected = browser;
            return _lastSelected;
        }
    }

    public string LastUsedFlags => _lastUsedFlags ??= ReadFlags();

    public void RememberBrowser(ChromiumBrowserKind browser)
    {
        _lastSelected = browser;
        Write(_browserPath, browser.ToString());
    }

    public void RememberFlags(string flags)
    {
        _lastUsedFlags = flags;
        Write(_flagsPath, flags);
    }

    private string ReadFlags()
    {
        try
        {
            return string.Join(Environment.NewLine, BrowserPreviewFlags.Parse(Read(_flagsPath)));
        }
        catch (ArgumentException ex)
        {
            Debug.WriteLine(ex);
            return "";
        }
    }

    private static string? Read(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException ex) { Debug.WriteLine(ex); }
        catch (UnauthorizedAccessException ex) { Debug.WriteLine(ex); }
        return null;
    }

    private void Write(string path, string value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, value);
            File.Move(temporary, path, overwrite: true);
        }
        catch (IOException ex) { Debug.WriteLine(ex); }
        catch (UnauthorizedAccessException ex) { Debug.WriteLine(ex); }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException ex) { Debug.WriteLine(ex); }
            catch (UnauthorizedAccessException ex) { Debug.WriteLine(ex); }
        }
    }
}
