using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

// Spotify library widget (#1283): playlists, playlist tracks and liked songs, paged.
// Only read while the widget is on an enabled page, cached in memory, and only plays what it listed.
public sealed partial class SpotifyControl
{
    internal const string LibraryScopes = "playlist-read-private playlist-read-collaborative user-library-read";
    internal const string NoLibraryWidget = "Add a Spotify library widget to an enabled page";
    internal const string LibraryReconnect = "Reconnect Spotify to allow playlists";
    internal const string NotOwnPlaylist = "Spotify lists the tracks only of playlists you own or collaborate on";
    private const string LibraryGone = "That item is no longer available; refresh the list";
    internal const int LibraryPageSize = 50;
    // max 250 playlists, 500 tracks
    internal const int PlaylistPages = 5, TrackPages = 10;
    // refetch after 1 min, accept taps on items shown in the last 15 min
    private const long LibraryFresh = 60_000, LibraryKept = 15 * 60_000;
    private const int LibraryEntries = 64;

    private sealed record LibraryEntry(JsonObject Value, string[] Uris, (string ClientId, string ManualToken) Auth, long Generation, long ReadAt);
    private readonly Dictionary<string, LibraryEntry> _library = [];
    internal int LibraryCached { get { lock (_library) return _library.Count; } }

    internal static bool LibraryShown(AgentConfig cfg) => cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type == "spotify-library");

    // null for a manual token (scopes unknown)
    private bool? LibraryAllowed()
    {
        var token = _token;
        if (token is null || _tokenIsManual) return null;
        var granted = (token.Scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return LibraryScopes.Split(' ').All(granted.Contains);
    }

    private static JsonObject LibraryError(string message) => new() { ["connected"] = false, ["error"] = message };
    private static bool PlaylistUri(string? uri) => uri is not null && uri.StartsWith("spotify:playlist:", StringComparison.Ordinal) && PlaybackUri(uri);

    internal static JsonObject? PlaylistOf(JsonNode? playlist)
    {
        if (TrackOf(playlist) is not { } value) return null;
        value["artist"] = playlist!["owner"]?["display_name"]?.DeepClone() ?? JsonValue.Create("");
        return value;
    }

    // view: "playlists", "liked" or "playlist" (id must be a listed playlist)
    public async Task<JsonObject> Library(string? view, string? id, int page, CancellationToken ct)
    {
        if (!LibraryShown(_config.Get())) return LibraryError(NoLibraryWidget);
        if (view is not ("playlists" or "liked" or "playlist")) return LibraryError("Unknown Spotify library view");
        var cap = view == "playlists" ? PlaylistPages : TrackPages;
        if (page < 0 || page >= cap) return LibraryError("No more items");
        if (view == "playlist" ? !PlaylistUri(id) || HandedOut("playlists|", id!) is null : id is not null) return LibraryError(LibraryGone);
        var auth = CurrentAuth();
        var key = view + "|" + id + "|" + page;
        lock (_library)
        {
            // another client id or manual token: drop the old account's pages now, not on the next successful read
            foreach (var old in _library.Where(e => !Valid(e.Value, auth)).Select(e => e.Key).ToList()) _library.Remove(old);
            if (_library.TryGetValue(key, out var hit) && Now - hit.ReadAt < LibraryFresh) return hit.Value;
        }
        var generation = Interlocked.Read(ref _generation);
        JsonObject value;
        string[] uris = [];
        try
        {
            if (await Access(false, ct) is null) return LibraryError("Connect Spotify in desktop settings");
            // connected before the widget existed
            if (LibraryAllowed() == false) return new() { ["connected"] = true, ["reconnect"] = true, ["error"] = LibraryReconnect };
            var path = view switch
            {
                "playlists" => "me/playlists?",
                "liked" => "me/tracks?",
                // Feb 2026 API: /items, entries under "item"
                _ => "playlists/" + id!["spotify:playlist:".Length..] + "/items?additional_types=track,episode&",
            };
            var answer = await Request(HttpMethod.Get, path + $"limit={LibraryPageSize}&offset={page * LibraryPageSize}", null, ct);
            var items = (answer?["items"] as JsonArray ?? []).Take(LibraryPageSize)
                .Select(i => view == "playlists" ? PlaylistOf(i) : TrackOf(i?["item"] ?? i?["track"]))
                // skip local files / unplayable
                .Where(i => i?["id"] is JsonValue v && v.TryGetValue<string>(out var uri) && PlaybackUri(uri)).ToArray();
            uris = items.Select(i => i!["id"]!.GetValue<string>()).ToArray();
            value = new() { ["connected"] = true, ["items"] = new JsonArray(items), ["more"] = answer?["next"] is JsonValue && page + 1 < cap };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // not our playlist, can still play it whole
        catch (RefusedException ex) when (ex.Status == 403 && view == "playlist" && LibraryAllowed() == true)
        { value = new() { ["connected"] = true, ["items"] = new JsonArray(), ["more"] = false, ["note"] = NotOwnPlaylist }; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
        { return LibraryError(ex is IOException ? ex.Message : "Spotify is unavailable"); }
        lock (_gate) if (CurrentAuth() != auth || Interlocked.Read(ref _generation) != generation) return LibraryError("The Spotify account changed; try again");
        lock (_library)
        {
            foreach (var old in _library.Where(e => !Valid(e.Value, auth)).Select(e => e.Key).ToList()) _library.Remove(old);
            // a refresh doesn't take back what the older copy listed, it still counts for taps until it expires
            if (_library.Remove(key, out var previous) && !previous.Uris.SequenceEqual(uris)) _library[key + "#" + previous.ReadAt] = previous;
            while (_library.Count >= LibraryEntries) _library.Remove(_library.MinBy(e => e.Value.ReadAt).Key);
            _library[key] = new(value, uris, auth, generation, Now);
        }
        return value;
    }

    private bool Valid(LibraryEntry entry, (string ClientId, string ManualToken) auth) =>
        entry.Auth == auth && entry.Generation == Interlocked.Read(ref _generation) && Now - entry.ReadAt < LibraryKept;

    private LibraryEntry? HandedOut(string prefix, string uri)
    {
        var auth = CurrentAuth();
        lock (_library) return _library.Where(e => e.Key.StartsWith(prefix, StringComparison.Ordinal) && Valid(e.Value, auth) && e.Value.Uris.Contains(uri))
            .Select(e => e.Value).MaxBy(e => e.ReadAt);
    }

    // no context = liked song, plays with the rest of its page
    private async Task<DeckResult?> PlayFromLibrary(string action, string? id, string? context, CancellationToken ct)
    {
        if (!LibraryShown(_config.Get())) return new(false, NoLibraryWidget);
        if (id is null || !PlaybackUri(id)) return new(false, LibraryGone);
        // the account the item was listed for; a reconnect while the play waits must not send it to the new one
        var generation = Interlocked.Read(ref _generation);
        var auth = CurrentAuth();
        JsonObject body;
        if (action == "play-playlist")
        {
            if (!PlaylistUri(id) || HandedOut("playlists|", id) is null) return new(false, LibraryGone);
            body = new() { ["context_uri"] = id };
        }
        else if (context is not null)
        {
            if (!PlaylistUri(context) || HandedOut("playlists|", context) is null || HandedOut("playlist|" + context + "|", id) is null)
                return new(false, LibraryGone);
            body = new() { ["context_uri"] = context, ["offset"] = new JsonObject { ["uri"] = id } };
        }
        else
        {
            if (HandedOut("liked|", id) is not { } page) return new(false, LibraryGone);
            body = new() { ["uris"] = new JsonArray(page.Uris[Array.IndexOf(page.Uris, id)..].Select(u => (JsonNode?)u).ToArray()) };
        }
        await Request(HttpMethod.Put, "me/player/play" + DeviceQuery(), body, ct, (generation, auth));
        return null;
    }
}
