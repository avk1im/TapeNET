using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;

using Microsoft.Win32;

using AiNET;

namespace TapeWinNET;


/// <summary>
/// Provider-specific endpoint editing for the AI provider dialogs: a one-line
///  address box for URL providers, a file picker for file-based models and a
///  folder picker for folder-based models, as advertised by
///  <see cref="AiProviderDescriptor.EndpointKind"/>.
/// </summary>
/// <remarks>
/// The dialogs are thin wrappers; the input → <see cref="Uri"/> conversion lives
///  in pure functions (<see cref="TryBuildEndpoint"/> and friends) so it can be
///  unit-tested without UI.
/// </remarks>
internal static class EndpointEditor
{
    private const string UrlPrefill       = "http://";
    private const string ExampleUrl       = "http://192.168.1.50:11434";
    private const string AllFilesFilter   = "All files (*.*)|*.*";
    private const string InvalidTitle     = "Invalid Address";

    /// <summary>
    /// Lets the user enter or pick a new endpoint for a provider.
    /// </summary>
    /// <param name="owner">Owner window of the dialogs.</param>
    /// <param name="title">Dialog title, e.g. "Add Provider" or "Edit Provider".</param>
    /// <param name="descriptor">
    /// Provider descriptor; <c>null</c> (e.g. a retired provider) falls back to URL entry.
    /// </param>
    /// <param name="displayName">Provider name shown in the prompt.</param>
    /// <param name="current">Current endpoint used to pre-fill the input, if any.</param>
    /// <param name="isBuiltIn">
    /// Whether the descriptor default applies to this entry (shown as "default"
    ///  rather than as an example).
    /// </param>
    /// <returns>
    /// The new endpoint, or <c>null</c> when cancelled or invalid (a warning has
    ///  already been shown in the latter case).
    /// </returns>
    public static Uri? Edit(Window owner, string title, AiProviderDescriptor? descriptor,
                            string displayName, Uri? current, bool isBuiltIn)
    {
        var kind = descriptor?.EndpointKind ?? AiEndpointKind.Url;
        var caption = BuildCaption(title, displayName, descriptor?.EndpointHint);

        var input = kind switch
        {
            AiEndpointKind.File   => PickFile(owner, caption, descriptor?.EndpointFilter, current),
            AiEndpointKind.Folder => PickFolder(owner, caption, current),
            _                     => AskUrl(owner, title, descriptor, displayName, current, isBuiltIn),
        };

        if (input is null)
            return null;

        if (TryBuildEndpoint(kind, input, out var endpoint))
            return endpoint;

        SimpleBox.Show(owner, BuildInvalidMessage(kind, input), InvalidTitle,
            MessageBoxButton.OK, MessageBoxImage.Warning);
        return null;
    }

    // ───────────────────────────────────────────────────────────────────────
    //  Dialogs
    // ───────────────────────────────────────────────────────────────────────

    private static string? AskUrl(Window owner, string title, AiProviderDescriptor? descriptor,
                                  string displayName, Uri? current, bool isBuiltIn)
    {
        var ask = new AskDialog(title, BuildUrlPrompt(descriptor, displayName, isBuiltIn),
            current?.ToString() ?? UrlPrefill) { Owner = owner };

        return ask.ShowDialog() == true ? ask.Answer : null;
    }

    private static string? PickFile(Window owner, string caption, string? filter, Uri? current)
    {
        var dlg = new OpenFileDialog
        {
            Title           = caption,
            Filter          = BuildFileFilter(filter),
            CheckFileExists = true,
        };

        if (LocalPathOf(current) is { } path)
        {
            if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                dlg.InitialDirectory = dir;
            dlg.FileName = Path.GetFileName(path);
        }

        return dlg.ShowDialog(owner) == true ? dlg.FileName : null;
    }

    private static string? PickFolder(Window owner, string caption, Uri? current)
    {
        var dlg = new OpenFolderDialog { Title = caption };

        // Open inside the current folder so "Select Folder" keeps it as is.
        if (LocalPathOf(current) is { } path)
        {
            if (Directory.Exists(path))
                dlg.InitialDirectory = path;
            else if (Path.GetDirectoryName(path) is { } parent && Directory.Exists(parent))
                dlg.InitialDirectory = parent;
        }

        return dlg.ShowDialog(owner) == true ? dlg.FolderName : null;
    }

    // ───────────────────────────────────────────────────────────────────────
    //  Pure helpers (unit-tested)
    // ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Converts user input into an endpoint of the given kind.
    /// </summary>
    /// <remarks>
    /// <see cref="AiEndpointKind.Url"/> requires an absolute <c>http(s)://</c>
    ///  address with a host; this rejects inputs like <c>localhost:11434</c>,
    ///  which would otherwise parse as a URI with scheme "localhost".
    /// <see cref="AiEndpointKind.File"/> and <see cref="AiEndpointKind.Folder"/>
    ///  accept a fully qualified local/UNC path (optionally quoted, as produced
    ///  by Explorer's "Copy as path") or a <c>file://</c> URI, and yield a
    ///  <c>file:///</c> URI. Existence is not checked here; the provider probe does that.
    /// </remarks>
    internal static bool TryBuildEndpoint(AiEndpointKind kind, string? input,
                                          [NotNullWhen(true)] out Uri? endpoint)
    {
        endpoint = null;
        var text = input?.Trim().Trim('"').Trim();
        if (string.IsNullOrEmpty(text))
            return false;

        if (kind == AiEndpointKind.Url)
        {
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
                uri.Host.Length > 0)
            {
                endpoint = uri;
                return true;
            }
            return false;
        }

        var path = ToLocalPath(text);
        if (path is null)
            return false;

        if (kind == AiEndpointKind.Folder)
            path = Path.TrimEndingDirectorySeparator(path);

        endpoint = new Uri(path);
        return true;
    }

    /// <summary>The local path behind a <c>file://</c> endpoint, or <c>null</c>.</summary>
    internal static string? LocalPathOf(Uri? endpoint) =>
        endpoint is { IsAbsoluteUri: true, IsFile: true } ? endpoint.LocalPath : null;

    /// <summary>
    /// The file-dialog filter: the descriptor's filter (when present) followed
    ///  by "All files".
    /// </summary>
    internal static string BuildFileFilter(string? descriptorFilter) =>
        string.IsNullOrWhiteSpace(descriptorFilter)
            ? AllFilesFilter
            : $"{descriptorFilter}|{AllFilesFilter}";

    /// <summary>
    /// Prompt for the one-line URL box. Built-in entries show the descriptor
    ///  default as "default"; others show it (or a generic LAN address) as an example.
    /// </summary>
    internal static string BuildUrlPrompt(AiProviderDescriptor? descriptor, string displayName, bool isBuiltIn)
    {
        var defaultEp = descriptor?.DefaultEndpoint;
        var suffix = isBuiltIn
            ? defaultEp is not null ? $" (default {defaultEp})" : string.Empty
            : $" (for example {defaultEp?.ToString() ?? ExampleUrl})";

        var prompt = $"Endpoint address for {displayName}{suffix}:";
        return descriptor?.EndpointHint is { Length: > 0 } hint
            ? $"{prompt}\n{hint}"
            : prompt;
    }

    /// <summary>Picker caption: title, provider and the descriptor hint when present.</summary>
    internal static string BuildCaption(string title, string displayName, string? hint) =>
        string.IsNullOrWhiteSpace(hint)
            ? $"{title}: {displayName}"
            : $"{title}: {displayName} — {hint}";

    private static string BuildInvalidMessage(AiEndpointKind kind, string input) => kind switch
    {
        AiEndpointKind.File   => $"'{input}' is not a fully qualified file path.",
        AiEndpointKind.Folder => $"'{input}' is not a fully qualified folder path.",
        _                     => $"'{input}' is not a valid http:// or https:// address.",
    };

    /// <summary>
    /// Normalizes a fully qualified path or a <c>file://</c> URI string to a
    ///  local path; <c>null</c> for relative paths, other schemes or malformed input.
    /// </summary>
    private static string? ToLocalPath(string text)
    {
        try
        {
            if (Path.IsPathFullyQualified(text))
                return Path.GetFullPath(text);

            if (text.StartsWith(Uri.UriSchemeFile + ":", StringComparison.OrdinalIgnoreCase) &&
                Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.IsFile &&
                Path.IsPathFullyQualified(uri.LocalPath))
            {
                return Path.GetFullPath(uri.LocalPath);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Malformed path: fall through to "invalid".
        }
        return null;
    }
}
