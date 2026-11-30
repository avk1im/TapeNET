namespace AiNET;

/// <summary>
/// How a provider's endpoint is entered and validated by a host UI.
/// </summary>
/// <remarks>
/// Plain-data hint carried by <see cref="AiProviderDescriptor.EndpointKind"/>;
///  AiNET itself does not act on it. Hosts map it onto their own input
///  controls (one-line address box, file picker, folder picker).
/// </remarks>
public enum AiEndpointKind
{
    /// <summary>An <c>http(s)://</c> address entered as one line of text (default).</summary>
    Url,

    /// <summary>A <c>file:///</c> URI to a single file, chosen with a file picker.</summary>
    File,

    /// <summary>A <c>file:///</c> URI to a directory, chosen with a folder picker.</summary>
    Folder,
}
