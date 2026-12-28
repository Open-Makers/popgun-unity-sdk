# Your First Multiplayer Game in Unity 6 (10 Minutes)

You have never opened Unity before, but you already have a hosted PopGun server.
In about ten minutes you will go from an empty 3D scene to a live multiplayer
session: your ship, five bot ships, WASD movement, and a ping readout.

**You need:** Unity 6 (6000.3 LTS or newer) with the 3D (URP or Built-in) template,
and the address of your hosted PopGun server. No server binaries are required.

---

## Step 0 — Grab your server address and install the SDK

1. Open the **PopGun Server Panel**, select your server, and open
   **Overview → Connection** (it is also listed under **Games & SDK**).
   Copy the address. It looks like `<YOUR_SERVER_HOST>:<PORT>`, for example
   `eu1-space.popgun.gg:27015`.
2. In Unity create a new project from the **Universal 3D** (or **3D**) template.
3. Download `popgun-unity-sdk-v<version>.zip` from the latest release of
   [`Open-Makers/popgun-unity-sdk`](https://github.com/Open-Makers/popgun-unity-sdk/releases/latest)
   and unzip it. You get a `com.popgun.sdk` folder; move it to a permanent place
   outside your project (for example next to the project folder).
4. In Unity open **Window → Package Manager**, click **+ → Install package from
   disk…** and pick `com.popgun.sdk/package.json`.

   Do not use the Git URL: the source repository does not contain the prebuilt
   native libraries, only the release zip does.
5. **macOS only:** macOS blocks downloaded native libraries. In a terminal, from
   your project folder, run:

   ```bash
   xattr -dr com.apple.quarantine <path-to-unzipped>/com.popgun.sdk
   ```

6. Allow the legacy keyboard API used below:
   **Edit → Project Settings → Player → Other Settings → Active Input Handling →
   Both**, then let Unity restart.

## Step 1 — Know the 4 panels and verify the package

Unity's editor is four panels:

| Panel | Where | What it is |
|---|---|---|
| **Hierarchy** | left | every object in the open scene |
| **Scene / Game** | centre | `Scene` to edit, `Game` to see what the player sees |
| **Inspector** | right | the components of the selected object |
| **Project / Console** | bottom | your files, and your logs and errors |

Check that the package installed: in the **Project** panel scroll down to
**Packages** and look for **PopGun Multiplayer SDK**.

![Project panel: Packages → PopGun Multiplayer SDK](./images/01-package-manager-tree.webp)

If the Console shows `NUnit` or `TestAttribute` compile errors, open Package Manager (**Unity Registry**) and install **Test Framework**; the standard 3D templates already include it.

If the Console shows a `DllNotFoundException`, redo the `xattr` command from
Step 0 and restart Unity.

## Step 2 — Add `PopgunClient` and connect to your server

1. In **Hierarchy** click **+ → Create Empty** and rename it
   `PopgunConnectionManager`.
2. In **Project** create a folder `Scripts`, then **Create → MonoBehaviour
   Script** named `MyFirstPopgunConnector`. Paste the script below, replacing
   the whole file. It is the only script in this tutorial; Steps 3 and 4 explain
   its parts.
3. Drag `MyFirstPopgunConnector` onto `PopgunConnectionManager`. Because of
   `[RequireComponent]`, Unity adds the **Popgun Client** component for you.

```csharp
using System.Collections.Generic;
using Popgun.Sdk;
using UnityEngine;

[RequireComponent(typeof(PopgunClient))]
public sealed class MyFirstPopgunConnector : MonoBehaviour
{
    [SerializeField] private string serverAddress = "<YOUR_SERVER_HOST>:<PORT>";
    [SerializeField] private bool autoConnect = true;
    [SerializeField] private uint spawnBots = 5;

    private PopgunClient _client;
    private bool _botsRequested;
    private readonly Dictionary<ulong, GameObject> _ships = new();
    private readonly HashSet<ulong> _seen = new();

    private void Start()
    {
        _client = GetComponent<PopgunClient>();
        _client.SetRulesName("space");
        if (autoConnect && !_client.Connect(serverAddress))
        {
            Debug.LogError($"Could not start connecting to '{serverAddress}'.");
        }
    }

    private void Update()
    {
        if (!_client.IsConnected)
        {
            return;
        }

        if (!_botsRequested)
        {
            _botsRequested = true;
            Debug.Log("Connected to PopGun!");
            _client.ConfigureBots(spawnBots, 1);
        }

        // Entities is a ReadOnlySpan: iterate it right here, never store it.
        _seen.Clear();
        foreach (ref readonly var entity in _client.Entities)
        {
            _seen.Add(entity.Id);
            var ship = GetOrCreateShip(entity);
            ship.transform.SetPositionAndRotation(
                PopgunCoords.ServerToUnityPosition(entity),
                Quaternion.Euler(
                    PopgunCoords.ServerPitchRadToUnityDegrees(entity.Pitch),
                    PopgunCoords.ServerYawRadToUnityDegrees(entity.Yaw),
                    0f));
            if (entity.IsLocalPlayer)
            {
                FollowWithCamera(ship.transform);
            }
        }
        RemoveShipsNotSeen();

        _client.SetMoveInput3D(
            Input.GetAxisRaw("Horizontal"),
            (Input.GetKey(KeyCode.E) ? 1f : 0f) - (Input.GetKey(KeyCode.Q) ? 1f : 0f),
            Input.GetAxisRaw("Vertical"));
    }

    private GameObject GetOrCreateShip(in PopgunEntity entity)
    {
        if (_ships.TryGetValue(entity.Id, out var existing))
        {
            return existing;
        }

        var ship = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ship.name = (entity.IsLocalPlayer ? "LocalShip_" : "RemoteShip_") + entity.Id;
        ship.GetComponent<Renderer>().material.color = entity.IsLocalPlayer ? Color.cyan : Color.red;
        _ships[entity.Id] = ship;
        return ship;
    }

    private void RemoveShipsNotSeen()
    {
        foreach (var id in new List<ulong>(_ships.Keys))
        {
            if (!_seen.Contains(id))
            {
                Destroy(_ships[id]);
                _ships.Remove(id);
            }
        }
    }

    private static void FollowWithCamera(Transform target)
    {
        var cam = Camera.main.transform;
        cam.position = target.position + new Vector3(0f, 10f, -20f);
        cam.LookAt(target);
    }

    private void OnGUI()
    {
        var stats = _client.NetStats;
        GUI.Label(new Rect(10, 10, 600, 100),
            $"Status: {_client.StatusText}\n" +
            $"Player ID: #{_client.PlayerId}  |  Snapshot Tick: {_client.SnapshotTick}\n" +
            $"Entities: {_client.Entities.Length} replicated ships  |  RTT: {stats.RttMs:F1} ms\n" +
            "Controls: WASD move · Q/E down/up");
    }
}
```

4. Select `PopgunConnectionManager`. In **Inspector** you now see two
   components. **Popgun Client** holds `Rules Name` (`space`) and `Player Name`;
   **My First Popgun Connector** holds your server address.

![Inspector: the Popgun Client component with Rules Name space](./images/02-popgun-client-component.webp)

5. Paste the address you copied in Step 0 into **Server Address**, leave
   **Auto Connect** ticked and **Spawn Bots** at `5`.
6. Press **Play**. Open the **Console** tab: you should see
   `Connected to PopGun!`. If not, check the address and that your server is
   running in the panel (the Console prints the failure; `Status:` on screen
   shows the connection state).

What the script uses: `client.SetRulesName("space")` picks the game rules,
`client.Connect(address)` starts the connection (it finishes asynchronously),
and `client.IsConnected` turns `true` once you are in.

## Step 3 — Spawn bots and render live 3D ships

Once connected, the script calls `client.ConfigureBots(5, 1)` exactly once:
five server-side bots (difficulty `1`) join your session.

Every frame it reads `client.Entities`, the list of ships the server replicates
to you, and draws one cube for each. Your own ship is cyan (`IsLocalPlayer`),
everybody else is red.

Server and Unity disagree about handedness, so never use `entity.X/Y/Z` or
`entity.Yaw` directly: convert with `PopgunCoords.ServerToUnityPosition(entity)`
and `PopgunCoords.ServerYawRadToUnityDegrees(entity.Yaw)`.

Press **Play** again. In **Hierarchy** a `LocalShip_…` and five `RemoteShip_…`
objects appear while the session runs, and the on-screen status confirms it:

![Hierarchy during Play Mode: one LocalShip and five RemoteShip objects](./images/03-hierarchy-ships.webp)

![On-screen status: connected, 6 replicated ships, RTT in milliseconds](./images/04-game-status.webp)

> Your numbers (player ID, tick, RTT) will differ from the screenshot. RTT
> depends on your distance to the server.

## Step 4 — Move with WASD and check your ping

`client.SetMoveInput3D(right, up, forward)` sends thrust each frame: `A`/`D`
is `right`, `W`/`S` is `forward`, `E`/`Q` is `up`. Click the **Game** view so it
has focus, then hold `W`: your cyan cube flies away and the camera follows.

`client.NetStats` holds the link telemetry. The on-screen label shows
`NetStats.RttMs`; `PacketLoss`, `RxKbps`, `TxKbps` and `SnapshotHz` are there too.

### Top 3 beginner gotchas

1. **`client.Entities` is a `ReadOnlySpan<PopgunEntity>`.** Use it directly in
   a `foreach` inside `Update()`. You cannot store it in a field or capture it in
   a lambda, and copying entities into your own list every frame allocates
   garbage.
2. **Convert coordinates.** Always go through
   `PopgunCoords.ServerToUnityPosition` and `ServerYawRadToUnityDegrees` /
   `ServerPitchRadToUnityDegrees`. Skipping this mirrors your world.
3. **macOS and two windows.** If you see `DllNotFoundException`, run the
   `xattr -dr com.apple.quarantine` command from Step 0. To test with two
   Unity or built-player windows, tick **Edit → Project Settings → Player →
   Resolution and Presentation → Run In Background**, or the unfocused window
   stops sending input.

## Where next

You now have the full client loop: connect, read replicated entities, convert
coordinates, send input. Swap the cubes for your own models and keep the loop.
