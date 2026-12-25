// SharingService: export of creations / profiles / sequences as JSON text and import of such text (file upload or paste).
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.CreationManagement.Sharing;

namespace BrickController2.Web.Services;

/// <summary>
/// The kind of shared document found in an import.
/// </summary>
public enum ShareKind
{
    /// <summary>
    /// Not recognised.
    /// </summary>
    Unknown,

    /// <summary>
    /// A creation with all its profiles.
    /// </summary>
    Creation,

    /// <summary>
    /// One controller profile.
    /// </summary>
    Profile,

    /// <summary>
    /// A sequence.
    /// </summary>
    Sequence,
}

/// <summary>
/// Serialises with the sharing format of the core (<c>{"ct":type,"p":payload}</c>). The clipboard based parts of the
/// core sharing managers are not used; only their JSON handling is. Name conflicts on import are resolved by the
/// creation manager (a numeric suffix), like in the app.
/// </summary>
public sealed class SharingService
{
    private readonly ICreationManager _creations;
    private readonly ISharingManager<Creation> _creationSharing;
    private readonly ISharingManager<ControllerProfile> _profileSharing;
    private readonly ISharingManager<Sequence> _sequenceSharing;

    /// <summary>
    /// Creates the service.
    /// </summary>
    public SharingService(ICreationManager creations, ISharingManager<Creation> creationSharing, ISharingManager<ControllerProfile> profileSharing, ISharingManager<Sequence> sequenceSharing)
    {
        _creations = creations;
        _creationSharing = creationSharing;
        _profileSharing = profileSharing;
        _sequenceSharing = sequenceSharing;
    }

    /// <summary>
    /// Export as readable JSON.
    /// </summary>
    /// <param name="creation">The creation.</param>
    public Task<string> ExportAsync(Creation creation) => _creationSharing.ShareAsync(creation, compact: false);

    /// <summary>
    /// Export as readable JSON.
    /// </summary>
    /// <param name="profile">The profile.</param>
    public Task<string> ExportAsync(ControllerProfile profile) => _profileSharing.ShareAsync(profile, compact: false);

    /// <summary>
    /// Export as readable JSON.
    /// </summary>
    /// <param name="sequence">The sequence.</param>
    public Task<string> ExportAsync(Sequence sequence) => _sequenceSharing.ShareAsync(sequence, compact: false);

    /// <summary>
    /// A safe download file name for an item.
    /// </summary>
    /// <param name="name">Item name.</param>
    /// <param name="kind">Kind of item (picks the extension).</param>
    public static string FileName(string name, ShareKind kind)
    {
        var safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray()).Trim('_');
        return (safe.Length == 0 ? "item" : safe) + kind switch { ShareKind.Creation => ".bc2c.json", ShareKind.Profile => ".bc2p.json", _ => ".bc2s.json" };
    }

    /// <summary>
    /// Recognises the kind of a shared document without importing it.
    /// </summary>
    /// <param name="json">The document text.</param>
    public static ShareKind Detect(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("ct", out var ct))
            {
                var type = ct.GetString();
                if (type == Creation.Type)
                {
                    return ShareKind.Creation;
                }

                if (type == ControllerProfile.Type)
                {
                    return ShareKind.Profile;
                }

                return type == Sequence.Type ? ShareKind.Sequence : ShareKind.Unknown;
            }
        }
        catch (JsonException)
        {
            // not JSON at all
        }

        return ShareKind.Unknown;
    }

    /// <summary>
    /// Imports a creation; returns it (its name may carry a suffix).
    /// </summary>
    /// <param name="json">The document text.</param>
    /// <exception cref="InvalidOperationException">The text is not a creation.</exception>
    public async Task<Creation> ImportCreationAsync(string json)
    {
        var creation = Parse(() => _creationSharing.Import(json));
        await _creations.ImportCreationAsync(creation);
        return creation;
    }

    /// <summary>
    /// Imports a profile into a creation; returns it (its name may carry a suffix).
    /// </summary>
    /// <param name="creation">Target creation.</param>
    /// <param name="json">The document text.</param>
    public async Task<ControllerProfile> ImportProfileAsync(Creation creation, string json)
    {
        var profile = Parse(() => _profileSharing.Import(json));
        await _creations.ImportControllerProfileAsync(creation, profile);
        return profile;
    }

    /// <summary>
    /// Imports a sequence; returns it (its name may carry a suffix).
    /// </summary>
    /// <param name="json">The document text.</param>
    public async Task<Sequence> ImportSequenceAsync(string json)
    {
        var sequence = Parse(() => _sequenceSharing.Import(json));
        await _creations.ImportSequenceAsync(sequence);
        return sequence;
    }

    /// <summary>
    /// Copies a creation (profiles included) under a new name.
    /// </summary>
    /// <param name="creation">The creation.</param>
    /// <param name="newName">The new name.</param>
    public async Task<Creation> CopyAsync(Creation creation, string newName)
    {
        var copy = Parse(() => _creationSharing.Import(_creationSharing.ShareAsync(creation, compact: false).GetAwaiter().GetResult()));
        copy.Name = newName;
        await _creations.ImportCreationAsync(copy);
        return copy;
    }

    /// <summary>
    /// Copies a profile inside its creation under a new name.
    /// </summary>
    /// <param name="creation">The creation.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="newName">The new name.</param>
    public async Task<ControllerProfile> CopyAsync(Creation creation, ControllerProfile profile, string newName)
    {
        var copy = Parse(() => _profileSharing.Import(_profileSharing.ShareAsync(profile, compact: false).GetAwaiter().GetResult()));
        copy.Name = newName;
        await _creations.ImportControllerProfileAsync(creation, copy);
        return copy;
    }

    /// <summary>
    /// Copies a sequence under a new name.
    /// </summary>
    /// <param name="sequence">The sequence.</param>
    /// <param name="newName">The new name.</param>
    public async Task<Sequence> CopyAsync(Sequence sequence, string newName)
    {
        var copy = Parse(() => _sequenceSharing.Import(_sequenceSharing.ShareAsync(sequence, compact: false).GetAwaiter().GetResult()));
        copy.Name = newName;
        await _creations.ImportSequenceAsync(copy);
        return copy;
    }

    /// <summary>
    /// Runs a deserialisation and turns every failure into one readable exception.
    /// </summary>
    private static T Parse<T>(Func<T> import)
    {
        try
        {
            return import();
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new UiMessageException(UiText.Key("The file is not a valid BrickController2 export: {0}"), ex, ex.Message);
        }
    }
}
