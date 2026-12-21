# NatterProxLink v1

NatterProxLink is a local Windows positional-audio exchange between a game integration and the Natter desktop. The Natter native helper creates up to 16 mappings of 65,536 bytes in the current Windows session, named `Local\NatterProxLink-v1-00` through `Local\NatterProxLink-v1-15`. Each mapping has a mutex named by appending `-writer`. An adapter opens existing objects and never creates them. All fields are little-endian. Unused bytes are zero.

The adapter offers its game metadata before the user consents. The native helper grants only the selected, current game instance. The adapter may send positional data once its instance, host nonce and grant generation agree with the current grant. The helper validates every frame. Natter derives the current voice room and authenticated peer independently of the adapter. Game context and group matching are cooperative game-session hints. Ordinary voice and server permissions remain authoritative.

## Layout

| Offset | Field |
| --- | --- |
| 0 | Four ASCII bytes `NPL1` |
| 4 | `u32` protocol version, 1 |
| 8 | `u32` mapping size, 65,536 |
| 12 | `u32` slot index, 0–15 |
| 16 | 16 random bytes, host nonce |
| 32–63 | Reserved |
| 64 | `u32` writer sequence (odd during update, even after publication) |
| 68 | `u32` flags: bit 0 active sample, bit 1 native context, bit 2 identified roster |
| 72 | 16 nonzero random bytes, writer instance |
| 88 | `u32` writer process ID |
| 92 | `u32` self player ID (0 for unrostered telemetry) |
| 96 | `u64` strictly increasing writer tick |
| 104 | `u32` roster count (0–63) |
| 108, 110 | `u16` UTF-8 game ID and display-name byte lengths |
| 112, 208 | 96-byte UTF-8 game ID and display-name buffers |
| 304 | 32-byte native game-session SHA-256 context digest, zero if absent |
| 336 | Nine `f64` values: position XYZ, forward XYZ, up XYZ |
| 408, 433 | 25-byte NUL-padded ASCII team and radio strings |
| 458–463 | Reserved |
| 464 | Roster starts here, 160 bytes per entry, at most 63 entries |
| 10544 | `u64` grant generation echo, zero on metadata-only offers |
| 32768 | `u32` host sequence (odd during update, even after publication) |
| 32772 | `u32` grant state: 0 idle, 1 awaiting consent, 2 granted, 3 declined, 4 revoked |
| 32776 | 16-byte writer instance echo |
| 32792 | `u64` host grant generation |
| 32800 | `u32` flags: bit 0 eligible voice room, bit 1 identified roster, bit 2 native-context exchange, bit 3 acoustic metadata |
| 32804 | Reserved |
| 32808 | `u64` increasing host heartbeat |

Game IDs use lowercase ASCII letters, numbers, full stops and hyphens, beginning with a letter, 3–95 bytes. Display names are 1–72 UTF-8 bytes without control characters. Position uses right-handed coordinates in metres, with world X to the right/east, Y forward/north and Z up. Forward and up are nonzero, finite, perpendicular unit vectors. Team and radio identifiers use up to 24 ASCII letters, digits or hyphens.

Each roster entry uses these relative offsets.

| Offset | Field |
| --- | --- |
| 0 | `u32` positive player ID, unique in the roster and distinct from self |
| 4 | Reserved |
| 8 | Nine `f64` position, forward and up values |
| 80, 105 | 25-byte team and radio strings |
| 130–135 | Reserved |
| 136, 144 | `f64` occlusion and reverb amounts, 0–1 |
| 152–159 | Reserved |

An identified roster requires a native context and a positive self ID. Metadata-only offers may advertise context and roster flags, but self, roster count, context, pose, team, radio and grant-generation echo remain zero. A frame with no native context requires an explicitly selected positional group. The group code belongs to the Natter desktop and is never stored in the game mapping.

## Slot lifecycle

- The writer claims an empty slot under its mutex, using a fresh random instance and counter. It verifies the instance and host nonce every time it writes. It releases the mutex on the same thread after each short update, rather than holding a lease across frames.
- Writer and host mark their respective sequences odd, update their respective regions, execute a release barrier, then publish an even sequence. Readers copy a bounded frame after reading an even sequence and verify that the same even sequence remains afterwards. A successful mutex acquisition must also check that the writer instance still belongs to the adapter.
- The host advances its heartbeat on every poll. The writer closes an object if the heartbeat is unchanged for two seconds, so a crashed or superseded host cannot retain a grant. The host expires a writer after two seconds without increasing ticks, clears its writer region under the slot mutex and revokes the grant. A new host nonce or scope generation requires a fresh grant.
- A game-context change, room change, module disable, consent withdrawal or local session end revokes the active position exchange. The appropriate legacy game adapters and native Mumble Link support can continue through their existing path during migration.

Credit to the Mumble project and contributors for the positional Link interface used by the separate native 7 Days to Die integration. See [the Mumble Link documentation](https://www.mumble.info/documentation/developer/positional-audio/link-plugin/). Natter is an independent project and is not affiliated with or endorsed by Mumble.
