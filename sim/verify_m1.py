import json
import os
import subprocess
import threading
import time

SBOX_CLI = r"D:\SteamLibrary\steamapps\common\sbox\bin\managed\sbox-cli.exe"
PROJECT = r"C:\Pack\SandboxFlood\boatyfight"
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
        self._stderr_thread = threading.Thread(target=self._drain_stderr, daemon=True)
        self._stderr_thread.start()

    def _drain_stderr(self):
        for line in self.proc.stderr:
            line = line.rstrip("\r\n")
            if line:
                print(f"[stderr] {line}", flush=True)

    def send(self, method, params=None):
        msg_id = self.next_id
        self.next_id += 1
        payload = {"jsonrpc": "2.0", "id": msg_id, "method": method}
        if params is not None:
            payload["params"] = params
        self.proc.stdin.write(json.dumps(payload) + "\n")
        self.proc.stdin.flush()
        while True:
            line = self.proc.stdout.readline()
            if not line:
                raise RuntimeError(f"sbox-cli closed stdout id={msg_id}")
            line = line.strip()
            if not line:
                continue
            try:
                resp = json.loads(line)
            except json.JSONDecodeError:
                continue
            if resp.get("id") == msg_id:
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
        content = res.get("content", [])
        texts = [item.get("text", "") for item in content if item.get("type") == "text"]
        joined = "\n".join(texts)
        if res.get("isError"):
            return {"_isError": True, "raw": joined}
        try:
            return json.loads(joined) if joined.strip() else {}
        except json.JSONDecodeError:
            return {"raw": joined, "content": content}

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
    path = os.path.join(OUT_DIR, filename)
    with open(path, "w", encoding="utf-8") as f:
        f.write(code)
    return client.call_tool("call_tool", {"name": "run_csharp", "arguments": {"path": path}})


def main():
    print("Launching sbox-cli --project for M1 verification...", flush=True)
    client = McpClient([SBOX_CLI, "--project", PROJECT, "--startup-timeout", "420"])
    try:
        client.send("initialize", {
            "protocolVersion": "2024-11-05",
            "capabilities": {},
            "clientInfo": {"name": "boatyfight-m1-verify", "version": "1.0"},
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
        with open(os.path.join(OUT_DIR, "m1_compile.json"), "w", encoding="utf-8") as f:
            json.dump(comp, f, indent=2, ensure_ascii=False)

        for c in comp.get("Compilers", []):
            if "boatyfight" in c.get("Name", ""):
                print(f"COMPILER {c['Name']}: ok={c['Success']} errs={c['Errors']} warns={c['Warnings']}", flush=True)
                for d in c.get("Diagnostics", []):
                    print("  DIAG:", d, flush=True)

        if not status.get("LastCompileSucceeded"):
            print("ABORT: compile failed.", flush=True)
            return

        # Enter Play Mode
        play_res = client.call_tool("call_tool", {"name": "play_start", "arguments": {}})
        print("PLAY START:", json.dumps(play_res, ensure_ascii=False), flush=True)
        time.sleep(2.5)

        # 1. Inspect spawned M1 scene objects
        inspect_res = run_cs(client, "m1_inspect.cs", r"""
var scene = Game.ActiveScene;
var names = scene.GetAllObjects(true).Select(o => o.Name).Distinct().OrderBy(n => n).ToArray();
var pBoatGo = scene.Directory.FindByName("PlayerBoat").FirstOrDefault();
var eBoatGo = scene.Directory.FindByName("EnemyBoat").FirstOrDefault();
var playerGo = scene.Directory.FindByName("DeckPlayer").FirstOrDefault();
var oceanGo = scene.Directory.FindByName("OceanSurface").FirstOrDefault();

var pBoat = pBoatGo?.Components.GetAll().FirstOrDefault(c => c.GetType().FullName == "BoatyFight.BoatEntity");
var eBoat = eBoatGo?.Components.GetAll().FirstOrDefault(c => c.GetType().FullName == "BoatyFight.BoatEntity");
var ctrl = playerGo?.Components.GetAll().FirstOrDefault(c => c.GetType().FullName == "BoatyFight.DeckPlayerController");

var pPos = pBoatGo?.WorldPosition.ToString();
var ePos = eBoatGo?.WorldPosition.ToString();
var plPos = playerGo?.WorldPosition.ToString();
var pWater = pBoat?.GetType().GetProperty("TotalWaterCells")?.GetValue(pBoat);
var eWater = eBoat?.GetType().GetProperty("TotalWaterCells")?.GetValue(eBoat);
var pShells = pBoat?.GetType().GetProperty("StoredShells")?.GetValue(pBoat);

return new {
    objects = names,
    hasOcean = oceanGo != null,
    playerBoatPos = pPos,
    enemyBoatPos = ePos,
    deckPlayerPos = plPos,
    playerBoatWater = pWater,
    enemyBoatWater = eWater,
    playerShells = pShells,
    hasCtrl = ctrl != null
};
""")
        print("M1 INSPECT:", json.dumps(inspect_res, ensure_ascii=False), flush=True)

        # 2. Fetch CameraComponent GUIDs and capture both overview & first-person screenshots
        import base64
        cam_info = run_cs(client, "m1_cams.cs", r"""
var scene = Game.ActiveScene;
return scene.GetAllComponents<CameraComponent>().Select(c => new {
    name = c.GameObject.Name,
    id = c.Id.ToString(),
    isMain = c.IsMainCamera
}).ToArray();
""")
        print("CAMERAS:", json.dumps(cam_info, ensure_ascii=False), flush=True)

        def save_shot(tool_name, args, out_png):
            res = client.send("tools/call", {"name": "call_tool", "arguments": {"name": tool_name, "arguments": args}})
            saved = False
            for item in res.get("content", []):
                if item.get("type") == "image" and item.get("data"):
                    with open(out_png, "wb") as imgf:
                        imgf.write(base64.b64decode(item["data"]))
                    print(f"SAVED IMAGE: {out_png} ({os.path.getsize(out_png)} B)", flush=True)
                    saved = True
            if not saved:
                print(f"NO IMAGE for {out_png}: {str(res)[:400]}", flush=True)

        if isinstance(cam_info, list):
            for ci in cam_info:
                if ci["name"] == "OceanOverviewCamera":
                    save_shot("camera_screenshot", {"camera": ci["id"], "width": 960, "height": 540, "includeUi": False}, os.path.join(OUT_DIR, "m1_overview.png"))
                elif ci["name"] == "PlayerCamera":
                    save_shot("camera_screenshot", {"camera": ci["id"], "width": 960, "height": 540, "includeUi": True}, os.path.join(OUT_DIR, "m1_fpv.png"))

        # 3. Also test firing cannon shell at enemy boat via reflection to verify live hull breach & flooding!
        combat_res = run_cs(client, "m1_combat.cs", r"""
var scene = Game.ActiveScene;
var pBoatGo = scene.Directory.FindByName("PlayerBoat").FirstOrDefault();
var eBoatGo = scene.Directory.FindByName("EnemyBoat").FirstOrDefault();
if (pBoatGo == null || eBoatGo == null) return "MISSING BOATS";
var pBoat = pBoatGo.Components.GetAll().FirstOrDefault(c => c.GetType().FullName == "BoatyFight.BoatEntity");
var eBoat = eBoatGo.Components.GetAll().FirstOrDefault(c => c.GetType().FullName == "BoatyFight.BoatEntity");

var tookShell = (bool)pBoat.GetType().GetMethod("TryTakeShellFromRack").Invoke(pBoat, null);
var eCenter = (BoatyFight.Sim.Vec3)eBoat.GetType().GetMethod("GetAmmoRackWorldMeters").Invoke(eBoat, null);
var eBeforeRev = (uint)eBoat.GetType().GetProperty("TopologyRev").GetValue(eBoat);

// Apply a realistic cannon hit near enemy side waterline
var dmgArgs = new object[] { eCenter, 1.35f, (ushort)260, 0 };
var sunk = (bool)eBoat.GetType().GetMethod("ApplyBlastDamageWorld").Invoke(eBoat, dmgArgs);
var breached = (int)dmgArgs[3];
var eAfterRev = (uint)eBoat.GetType().GetProperty("TopologyRev").GetValue(eBoat);

return new {
    tookShell,
    breached,
    sunk,
    eBeforeRev,
    eAfterRev
};
""")
        print("M1 COMBAT TEST:", json.dumps(combat_res, ensure_ascii=False), flush=True)

        # Wait 1.5s for hull mesh refresh & ocean/buoyancy step
        time.sleep(1.5)

        if isinstance(cam_info, list):
            for ci in cam_info:
                if ci["name"] == "OceanOverviewCamera":
                    save_shot("camera_screenshot", {"camera": ci["id"], "width": 960, "height": 540, "includeUi": False}, os.path.join(OUT_DIR, "m1_overview_after_hit.png"))

        # Save console log
        console = client.call_tool("read_console", {"limit": 120, "minimumLevel": "Info"})
        with open(os.path.join(OUT_DIR, "m1_console.json"), "w", encoding="utf-8") as f:
            json.dump(console, f, indent=2, ensure_ascii=False)

        errors = client.call_tool("read_console", {"limit": 60, "minimumLevel": "Error"})
        print("CONSOLE ERRORS:", json.dumps(errors, ensure_ascii=False)[:1000], flush=True)

        client.call_tool("call_tool", {"name": "play_stop", "arguments": {}})
        print("PLAY STOPPED.", flush=True)
    finally:
        client.close()


if __name__ == "__main__":
    main()
