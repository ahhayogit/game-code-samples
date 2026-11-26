# Game code samples — Ahmet Haydar Öztürk

Selected C# files from my two Steam games. The full projects are private; these files are copied as they are in the
shipping code, so they reference types that are not in this repo and will not compile on their own. Code comments are
partly in Turkish (my working language).

- **OUTPOSTERS** (Unity 6): 1–4 player online co-op shooter, released on Steam in November 2026 —
  https://store.steampowered.com/app/4519480/
- **Bone Jours Tale** (Unity 7): single-player comedy action RPG, in development —
  https://store.steampowered.com/app/5589720/

How these were written: I am the only programmer on both games. Since 2025 I work with AI coding agents
(Claude Code) every day: I design the systems, set the rules, review and test every change, and the agent writes much
of the code under that direction. I can explain the design of every system here and why it works the way it does.

## OUTPOSTERS — networking (no third-party netcode)

Host-authoritative peer-to-peer over Steam, with a fixed-tick simulation that single-player and online share.

| File | What it shows |
|---|---|
| `outposters/net/NetWriter.cs`, `NetReader.cs` | Hand-written binary serialisation: growing reusable buffer, half-float positions, smallest-three quaternions. Write and read order must match byte for byte. |
| `outposters/net/GameNetTransport.cs` | Two Steam P2P channels: reliable ordered events and unreliable state snapshots. |
| `outposters/net/NetMessageType.cs` | The message table: one byte per message, ranged and tagged by direction (client→host, host→client). |
| `outposters/net/NetMessageDispatcher.cs` | Message type → handler routing; senders never know their listeners. |
| `outposters/net/NetworkSession.cs` | Session lifecycle: join, protocol version check, reconnection and host migration. |
| `outposters/net/KosuKontrolNoktasi.cs` | Run checkpoint used by host migration: a new host resumes the run from the last saved phase. Passed a live 4-player test where the host quit mid-wave. |
| `outposters/simulation/SimulationWorld.cs` | Entry point of the fixed-tick simulation, kept apart from input and rendering. |
| `outposters/pooling/` | Object pools behind near-zero runtime allocations during waves. |

## Bone Jours Tale — character and combat systems

The hero is a skeleton who loses and re-attaches his own parts during play.

| File | What it shows |
|---|---|
| `bone-jours-tale/characters/BonePieces.cs` | Lets the skinned skeleton come apart into rigid pieces and go back together: collapse into a pile, carry the skull in the hands, reassemble. Each piece is baked from the current skinned pose, so it keeps the exact shape it had on the body. |
| `bone-jours-tale/characters/SpringBones.cs` | Verlet spring bones for capes and straps: inertia, gravity, pull back to rest, pushed out of the body and the world. No allocations after the first frame. |
| `bone-jours-tale/characters/BodyIK.cs` | Humanoid IK pass: a planted foot stays pinned while the body dips, leans or reaches over it; head look-at. |
| `bone-jours-tale/combat/` | Blade sweep and contact solver (a blade never passes through a target), severing rules (when a blow takes a limb off, and why not), shared combat types (blows, parries, lock-on targets). |
| `bone-jours-tale/core/EventBus.cs` | Typed event bus between layered assemblies. |
| `bone-jours-tale/tools/ClearanceWatch.cs` | Test watchdog run during scripted autopilot playthroughs: each frame it measures the hero's hands, feet and skull, and any carried prop, against the scene's collision, and reports penetration deeper than 1 cm. |
| `bone-jours-tale/tools/PerfProbe.cs` | Frame-cost probe for player builds: CPU/GPU time, main-thread breakdown and render counters. |
