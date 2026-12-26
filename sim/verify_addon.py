import base64
import json
import os
import subprocess
import threading
import time

SBOX_CLI = r"D:\SteamLibrary\steamapps\common\sbox\bin\managed\sbox-cli.exe"
PROJECT = r"C:\Pack\SandboxFlood\boatyfight_addon"
OUT_DIR = r"C:\Pack\SandboxFlood\.verify"
os.makedirs(OUT_DIR, exist_ok=True)


class McpClient:
    def __init__(self, args):
        self.proc = subprocess.Popen(
            args,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            bufsize=1,
        )
        self.next_id = 1
        self._t = threading.Thread(target=self._drain, daemon=True)
        self._t.start()

    def _drain(self):
        for line in self.proc.stderr:
            line = line.rstrip("\r\n")
            if line:
                print(f"[stderr] {line}", flush=True)

    def send(self, method, params=None):
        mid = self.next_id
        self.next_id += 1
        payload = {"jsonrpc": "2.0", "id": mid, "method": method}
        if params is not None:
            payload["params"] = params
        self.proc.stdin.write(json.dumps(payload) + "\n")
        self.proc.stdin.flush()
        while True:
            line = self.proc.stdout.readline()
            if not line:
                raise RuntimeError(f"sbox-cli closed stdout id={mid}")
            line = line.strip()
            if not line:
                continue
            try:
                resp = json.loads(line)
            except json.JSONDecodeError:
                continue
            if resp.get("id") == mid:
                if "error" in resp:
                    raise RuntimeError(f"MCP error {method}: {resp['error']}")
                return resp.get("result")

    def notify(self, method, params=None):
        payload = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            payload["params"] = params
        self.proc.stdin.write(json.dumps(payload) + "\n")
        self.proc.stdin.flush()

    def call_tool(self, name, arguments=None):
        res = self.send("tools/call", {"name": name, "arguments": arguments or {}})
        texts = [i.get("text", "") for i in res.get("content", []) if i.get("type") == "text"]
        joined = "\n".join(texts)
        if res.get("isError"):
            return {"_isError": True, "raw": joined}
        try:
            return json.loads(joined) if joined.strip() else {}
        except json.JSONDecodeError:
            return {"raw": joined}

    def close(self):
        try:
            self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            self.proc.kill()


def run_cs(client, filename, code):
    p = os.path.join(OUT_DIR, filename)
    with open(p, "w", encoding="utf-8") as f:
        f.write(code)
    return client.call_tool("call_tool", {"name": "run_csharp", "arguments": {"path": p}})


def main():
    print("Launching sbox-cli --project boatyfight_addon ...", flush=True)
    client = McpClient([SBOX_CLI, "--project", PROJECT, "--startup-timeout", "420"])
    try:
        client.send("initialize", {
            "protocolVersion": "2024-11-05",
            "capabilities": {},
            "clientInfo": {"name": "bf-addon-verify", "version": "1.0"},
        })
        client.notify("notifications/initialized")

        status = None
        for i in range(60):
            status = client.call_tool("editor_status")
            print(f"[status {i}] compiling={status.get('IsCompiling')} ok={status.get('LastCompileSucceeded')} errs={status.get('LastCompileErrors')} scene={status.get('ActiveScene')}", flush=True)
            if not status.get("IsCompiling"):
                break
            time.sleep(1.5)

        comp = client.call_tool("call_tool", {"name": "compile_status", "arguments": {}})
        for c in comp.get("Compilers", []):
            if c.get("Errors", 0) > 0 or "boaty" in c.get("Name", "").lower() or "script" in c.get("Name", "").lower():
                print(f"COMPILER {c['Name']}: ok={c['Success']} errs={c['Errors']} warns={c['Warnings']}", flush=True)
                for d in c.get("Diagnostics", []):
                    print("  DIAG:", d, flush=True)

        # Check all addon assets & console errors
        console_err = client.call_tool("read_console", {"limit": 100, "minimumLevel": "Warn"})
        print("CONSOLE WARN/ERR:", console_err.get("raw", str(console_err))[:2000], flush=True)

        assets = client.call_tool("call_tool", {"name": "asset_search", "arguments": {"query": "bf_"}})
        print("ADDON ASSETS:", json.dumps(assets, ensure_ascii=False)[:1000], flush=True)

        # Enter Play Mode inside native Sandbox testing_scene
        play_res = client.call_tool("call_tool", {"name": "play_start", "arguments": {}})
        print("PLAY START:", json.dumps(play_res, ensure_ascii=False), flush=True)
        time.sleep(4.0)

        # Spawn Ocean + 2 Boats + Cannon + Shell + check .csx types loaded
        spawn_res = run_cs(client, "addon_spawn.cs", r"""
var scene = Game.ActiveScene;
var tOcean = TypeLibrary.GetType("BfOceanSurface")?.TargetType;
var tBoat = TypeLibrary.GetType("BfBoat")?.TargetType;
var tCannon = TypeLibrary.GetType("BfFixedCannon")?.TargetType;
var tShell = TypeLibrary.GetType("BfCannonShell")?.TargetType;
var tWeapon = TypeLibrary.GetType("BfWaterCannon")?.TargetType;

object res = new {
    scene = scene?.Name,
    hasOceanType = tOcean != null,
    hasBoatType = tBoat != null,
    hasCannonType = tCannon != null,
    hasShellType = tShell != null,
    hasWeaponType = tWeapon != null,
};

if (tOcean != null && tBoat != null)
{
    var basePos = new Vector3(0, 0, 1200);
    var ocean = GameObject.Clone("boatyfight/entities/bf_ocean.prefab", new Transform(basePos));
    var boatA = GameObject.Clone("boatyfight/entities/bf_boat.prefab", new Transform(basePos + new Vector3(-280, 0, 40)));
    var boatB = GameObject.Clone("boatyfight/entities/bf_boat.prefab", new Transform(basePos + new Vector3(280, 0, 40), Rotation.From(0, 180, 0)));
    var cannon = GameObject.Clone("boatyfight/entities/bf_fixed_cannon.prefab", new Transform(basePos + new Vector3(-160, 0, 110)));
    var shell = GameObject.Clone("boatyfight/entities/bf_cannon_shell.prefab", new Transform(basePos + new Vector3(-360, 0, 110)));
    var weapon = GameObject.Clone("boatyfight/weapons/bf_water_cannon.prefab", new Transform(basePos + new Vector3(-250, 40, 110)));

    var boatBComp = boatB?.Components.GetAll().FirstOrDefault(c => c.GetType().Name == "BfBoat");
    if (boatBComp != null)
    {
        boatBComp.GetType().GetProperty("IsEnemy")?.SetValue(boatBComp, true);
        boatBComp.GetType().GetMethod("RefreshHullMesh")?.Invoke(boatBComp, null);
    }

    res = new {
        scene = scene?.Name,
        hasOceanType = tOcean != null,
        hasBoatType = tBoat != null,
        hasCannonType = tCannon != null,
        hasShellType = tShell != null,
        hasWeaponType = tWeapon != null,
        oceanOk = ocean.IsValid(),
        boatAOk = boatA.IsValid(),
        boatBOk = boatB.IsValid(),
        cannonOk = cannon.IsValid(),
        shellOk = shell.IsValid(),
        weaponOk = weapon.IsValid(),
    };
}
return res;
""")
        print("ADDON SPAWN:", json.dumps(spawn_res, ensure_ascii=False), flush=True)

        time.sleep(2.0)

        # Verify physics: WaterCannon impulse actually moves boat, Cannon shell loads & breaches enemy boat!
        phys_res = run_cs(client, "addon_phys.cs", r"""
var scene = Game.ActiveScene;
var boats = scene.GetAllObjects(true).Where(o => o.Name.StartsWith("bf_boat")).ToList();
var boatA = boats.ElementAtOrDefault(0);
var boatB = boats.ElementAtOrDefault(1);
var compA = boatA?.Components.GetAll().FirstOrDefault(c => c.GetType().Name == "BfBoat");
var compB = boatB?.Components.GetAll().FirstOrDefault(c => c.GetType().Name == "BfBoat");
var rbA = boatA?.Components.Get<Rigidbody>();

var vBefore = rbA?.Velocity ?? Vector3.Zero;
compA?.GetType().GetMethod("ApplyImpulseSiAt")?.Invoke(compA, new object[] { boatA.WorldPosition, new Vector3(2600f, 0f, 0f) });
var vAfter = rbA?.Velocity ?? Vector3.Zero;

int breached = 0;
if (compB != null)
{
    var r = compB.GetType().GetMethod("ApplyBlastDamage")?.Invoke(compB, new object[] { boatB.WorldPosition, 2.0f, 260 });
    breached = r is int i ? i : 0;
    compB.GetType().GetMethod("AddWaterAtWorld")?.Invoke(compB, new object[] { boatB.WorldPosition, 1.2 });
}

var waterB = compB?.GetType().GetProperty("TotalWaterCells")?.GetValue(compB);
return new {
    boatCount = boats.Count,
    boatAVelBefore = vBefore.ToString(),
    boatAVelAfter = vAfter.ToString(),
    deltaVxInchesPerSec = vAfter.x - vBefore.x,
    deltaVxMetersPerSec = (vAfter.x - vBefore.x) / 39.37008f,
    boatBBreachedCells = breached,
    boatBWater = waterB
};
""")
        print("ADDON PHYS CHECK:", json.dumps(phys_res, ensure_ascii=False), flush=True)

        # Also verify camera screenshot of the spawned Sandbox addon boats & ocean!
        cam_info = run_cs(client, "addon_cams.cs", r"""
var scene = Game.ActiveScene;
return scene.GetAllComponents<CameraComponent>().Select(c => new {
    name = c.GameObject.Name,
    id = c.Id.ToString(),
    isMain = c.IsMainCamera
}).ToArray();
""")
        print("CAMERAS:", json.dumps(cam_info, ensure_ascii=False)[:400], flush=True)

        # Spawn a temporary overview camera so we get a clean shot of the two voxel boats
        ov_id = run_cs(client, "addon_ov.cs", r"""
var go = new GameObject(true, "VerifyOverviewCam");
go.WorldPosition = new Vector3(-420, -620, 1520);
go.WorldRotation = Rotation.LookAt(new Vector3(0, 0, 1210) - go.WorldPosition);
var cam = go.Components.Create<CameraComponent>();
cam.FieldOfView = 65f;
cam.ZFar = 16000f;
return cam.Id.ToString();
""")
        time.sleep(0.5)
        res = client.send("tools/call", {"name": "call_tool", "arguments": {"name": "camera_screenshot", "arguments": {"camera": ov_id["raw"].strip().strip('"') if isinstance(ov_id, dict) and ov_id.get("raw") else str(ov_id).strip().strip('"'), "width": 960, "height": 540, "includeUi": False}}})
        for item in res.get("content", []):
            if item.get("type") == "image" and item.get("data"):
                out_png = os.path.join(OUT_DIR, "addon_overview.png")
                with open(out_png, "wb") as imgf:
                    imgf.write(base64.b64decode(item["data"]))
                print(f"SAVED IMAGE: {out_png} ({os.path.getsize(out_png)} B)", flush=True)

        play_err = client.call_tool("read_console", {"limit": 100, "minimumLevel": "Error"})
        print("PLAY ERRORS:", play_err.get("raw", str(play_err))[:2000], flush=True)

        client.call_tool("call_tool", {"name": "play_stop", "arguments": {}})
        print("PLAY STOPPED.", flush=True)
    finally:
        client.close()


if __name__ == "__main__":
    main()
