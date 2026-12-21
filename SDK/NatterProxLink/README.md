# NatterProxLink SDK

NatterProxLink is Natter's Windows shared-memory interface for game positional voice. A game publishes its own position and full orientation; Natter handles session approval, current voice-room access and matching. Games do not need to manage JSON offer files, localhost URLs, a hosted Natter account or the Natter member roster for the self-position mode.

**Requires Natter 4.1.1 or later:** update both the Windows client and voice server before using a NatterProxLink integration. Install the game integration release that matches your game and loader. Choose the direct native binding or the supported companion path listed for your game.

## C# / .NET 8 on Windows

Include `NatterProxLink.cs` from the C# SDK directory in a Windows .NET 8 project:

```csharp
using Natter.GameVoice;

using var link = new NatterProxLink("com.studio.example", "Example Game");
var pose = new ProxPose(
    new ProxVector(10, 20, 1.8),
    new ProxVector(0, 1, 0),
    new ProxVector(0, 0, 1));
ProxLinkState state = link.Update(new ProxFrame("stable-game-match-id", pose));
```

Call `Update` about six times per second from a single adapter worker, replacing the example values with a snapshot of the game. Coordinates are metres in a right-handed world: X east/right, Y north/forward, Z up. Forward and up are perpendicular unit vectors and can include camera pitch and roll. Sample engine objects on the game thread and pass plain immutable values to the worker.

Pass null to `Update` in menus or when the player has no usable pose. Dispose the writer when the game exits. `Available` reports whether a compatible local host was found; `Approved` reports eligibility for the current host grant, with final frame and permission checks still performed by Natter.

Use a stable game ID and a native match identifier shared by participants in the same game session. Different servers and sessions must have different identifiers. When the game has no verified match ID, pass null and let the player choose a positional group in Natter. Never substitute a common game title for a match ID.

An optional identified roster uses `ProxFrame(matchId, localPose, members, selfId)`. Use unique positive player IDs and at most 63 other `ProxPlayer` entries, excluding self. Remote-player poses can include occlusion and reverb between 0 and 1; the SDK sends those amounts only when the host supports them. The self-only pose does not carry acoustic amounts.

`NatterProxLink.OpenNatter()` opens the fixed `natter://proxlink` link. Call it from an explicit **Open Natter** button. Updating a pose never launches Natter, joins a server or approves consent.

## Native C and C++

The Windows native library exposes these C-callable functions:

- `NatterProxLink_Open(gameId, title)` creates a writer handle. It can wait for Natter without starting it.
- `NatterProxLink_Update(handle, matchId, selfId, pose9, team, radio, members, count)` offers metadata or publishes a granted sample. Return values are -1 for invalid input, 0 while unavailable or awaiting approval, and 1 for an active publication.
- `NatterProxLink_Clear(handle)` withdraws the current pose while keeping the writer instance.
- `NatterProxLink_Close(handle)` withdraws and disposes the writer.

Strings are UTF-8, calls use the C calling convention, and `pose9` contains position XYZ, forward XYZ and up XYZ as nine doubles. In self-only mode use self ID 0 and a null member pointer with count 0. Native games, supported script modules, JNI bindings and older Unity/Mono plugins can use this interface without embedding a .NET 8 runtime inside the game.

Compile `native/NatterProxLink.cpp` with a Windows C++17 toolchain and link `bcrypt.lib`. Include `NatterProxLink.h` in the caller. The caller must match the architecture of the native library. Use the game's supported plugin or extension mechanism; a sandboxed script cannot assume it can load a Windows native library.

## Protocol and compatibility

The versioned binary layout is described in `PROTOCOL.md`. The SDK opens host-created memory and observes consent, instance, host nonce, grant generation and heartbeat. It announces metadata before approval and withholds positional data until a current grant exists. A stalled game or host expires automatically.

Ordinary voice, guest identities, room permissions and the server's Game proximity voice module remain authoritative. Matching hints do not authenticate a player or grant room access.

The revised 4.1.1 Windows client also detects games that publish standard Mumble Link positional data, including 7 Days to Die. Use the matching revised server, approve the prompt and choose a positional group when the game supplies no native session context. Users of the original 4.1.1 packages must manually reinstall both revised client and server. Credit to the Mumble project and contributors for Mumble Link. Natter is independent and is not affiliated with or endorsed by Mumble.

## Game loaders and companions

Choose a transport the game actually permits. A supported native plugin can call the writer directly. The Headliners uses a current-user Windows pipe to its companion; The Forest uses a BepInEx plugin and native writer. Sandboxed game mods can use their permitted export API with a companion that validates small, fresh samples and publishes through NatterProxLink. The companion must withdraw missing, stale or invalid positions and still follow Natter's normal session-consent flow.

Farming Simulator 25 has a game-mod and companion option. Project Zomboid and Space Engineers provide companion options alongside optional direct community-loader variants. Check the exact game and loader requirements on the chosen Marketplace release and install only one variant. These game integrations are development previews; live multiplayer verification is still pending.

See the [game integration guide](https://natter.officialgamershub.com/plugin-development/integrate-your-game.html) for the connection choices. The shared-memory protocol and SDK API are the same for both direct and companion writers.
