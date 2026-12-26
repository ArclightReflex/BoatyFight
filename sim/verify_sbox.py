import json
import os
import subprocess
import sys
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
        self.stderr_lines = []
        self._stderr_thread = threading.Thread(target=self._drain_stderr, daemon=True)
        self._stderr_thread.start()

    def _drain_stderr(self):
        for line in self.proc.stderr:
            line = line.rstrip("\r\n")
            if line:
                self.stderr_lines.append(line)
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
                raise RuntimeError(f"sbox-cli closed stdout while waiting for id={msg_id}. rc={self.proc.poll()}")
            line = line.strip()
            if not line:
                continue
            try:
                resp = json.loads(line)
            except json.JSONDecodeError:
                print(f"[stdout-raw] {line}", flush=True)
                continue
            if resp.get("id") == msg_id:
                if "error" in resp:
                    raise RuntimeError(f"MCP error for {method}: {resp['error']}")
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
        texts = []
        for item in content:
            if item.get("type") == "text":
                texts.append(item.get("text", ""))
        joined = "\n".join(texts)
        if res.get("isError"):
            return {"_isError": True, "raw": joined, "content": content}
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
            self.proc.terminate()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()


def main():
    print("Launching sbox-cli --project (startup timeout 420s for first-run asset index)...", flush=True)
    client = McpClient([SBOX_CLI, "--project", PROJECT, "--startup-timeout", "420"])
    try:
        init = client.send("initialize", {
            "protocolVersion": "2024-11-05",
            "capabilities": {},
            "clientInfo": {"name": "boatyfight-verify", "version": "1.0"},
        })
        print("INIT OK:", json.dumps(init.get("serverInfo", {}), ensure_ascii=False), flush=True)
        client.notify("notifications/initialized")

        # Wait for compile to settle
        status = None
        for i in range(60):
            status = client.call_tool("editor_status")
            print(f"[status {i}] compiling={status.get('IsCompiling')} ok={status.get('LastCompileSucceeded')} errs={status.get('LastCompileErrors')} scene={status.get('ActiveScene')}", flush=True)
            if not status.get("IsCompiling"):
                break
            time.sleep(1.5)

        with open(os.path.join(OUT_DIR, "editor_status.json"), "w", encoding="utf-8") as f:
            json.dump(status, f, indent=2, ensure_ascii=False)

        # Read console & compile diagnostics
        comp = client.call_tool("call_tool", {"name": "compile_status", "arguments": {}})
        with open(os.path.join(OUT_DIR, "compile_status.json"), "w", encoding="utf-8") as f:
            json.dump(comp, f, indent=2, ensure_ascii=False)
        print("COMPILE STATUS:", json.dumps(comp, ensure_ascii=False)[:2000], flush=True)

        console = client.call_tool("read_console", {"limit": 100, "minimumLevel": "Warn"})
        with open(os.path.join(OUT_DIR, "console_warn.json"), "w", encoding="utf-8") as f:
            json.dump(console, f, indent=2, ensure_ascii=False)

        # List toolsets
        toolsets = client.call_tool("list_toolsets")
        with open(os.path.join(OUT_DIR, "toolsets.json"), "w", encoding="utf-8") as f:
            json.dump(toolsets, f, indent=2, ensure_ascii=False)

        # Search for run_csharp and play tools
        if status and status.get("LastCompileSucceeded") is not False:
            # 1. Inspect available types & run ImpulseProbe via run_csharp inside editor play mode
            print("Starting play mode...", flush=True)
            play_res = client.call_tool("call_tool", {"name": "play_start", "arguments": {}})
            print("PLAY START:", json.dumps(play_res, ensure_ascii=False)[:500], flush=True)
            time.sleep(3.5)

            probe_cs = r"""
var scene = Game.ActiveScene;
if ( scene == null ) return "NO ACTIVE SCENE";

// 1. ImpulseProbe check (Test ApplyImpulseAt parameter order & units)
var cubeGo = new GameObject( true, "ImpulseProbeBox" );
cubeGo.WorldPosition = new Vector3( 0, 0, 200 );
var bc = cubeGo.Components.Create<BoxCollider>();
bc.Scale = new Vector3( 39.37008f, 39.37008f, 39.37008f );
var rb = cubeGo.Components.Create<Rigidbody>();
rb.Gravity = false;
rb.MassOverride = 100f;
var pb = rb.PhysicsBody;

var com = pb.MassCenter;
var pos1mY = com + new Vector3( 0, 39.37008f, 0 );
var impZ = new Vector3( 0, 0, 5000f );
pb.ApplyImpulseAt( impZ, pos1mY );
var after1V = pb.Velocity;
var after1W = pb.AngularVelocity;

pb.Velocity = Vector3.Zero;
pb.AngularVelocity = Vector3.Zero;
pb.ApplyImpulseAt( pos1mY, impZ );
var after2V = pb.Velocity;
var after2W = pb.AngularVelocity;

// Also inspect exact parameter names via reflection
var pbMethod = typeof(Sandbox.PhysicsBody).GetMethod("ApplyImpulseAt", new[] { typeof(Vector3), typeof(Vector3) });
var pbParams = pbMethod?.GetParameters().Select(p => p.Name + ":" + p.ParameterType.Name).ToArray();
var rbMethod = typeof(Sandbox.Rigidbody).GetMethod("ApplyImpulseAt", new[] { typeof(Vector3).MakeByRefType(), typeof(Vector3).MakeByRefType() });
var rbParams = rbMethod?.GetParameters().Select(p => p.Name + ":" + p.ParameterType.Name).ToArray();

// 2. BoatEntity spawn & step check (via reflection-safe Component lookup)
var boatGo = new GameObject( true, "ProbeBoat" );
boatGo.WorldPosition = new Vector3( 0, 0, 0 );
var boatType = TypeLibrary.GetType("BoatyFight.BoatEntity")?.TargetType;
var boat = boatType != null ? boatGo.Components.Create( TypeLibrary.GetType( boatType ) ) : null;

return new {
    scene = scene.Name,
    mass = pb.Mass,
    com = com.ToString(),
    pbParams,
    rbParams,
    pb_call1_imp_pos_vel = after1V.ToString(),
    pb_call1_imp_pos_angVel = after1W.ToString(),
    pb_call2_pos_imp_vel = after2V.ToString(),
    pb_call2_pos_angVel = after2W.ToString(),
    boatTypeFound = boatType != null,
    boatCreated = boat != null,
    boatInitialPos = boatGo.WorldPosition.ToString()
};
"""
            probe_path = os.path.join(OUT_DIR, "probe_impulse.cs")
            with open(probe_path, "w", encoding="utf-8") as f:
                f.write(probe_cs)

            probe_res = client.call_tool("call_tool", {"name": "run_csharp", "arguments": {"path": probe_path}})
            with open(os.path.join(OUT_DIR, "probe_impulse_result.json"), "w", encoding="utf-8") as f:
                json.dump(probe_res, f, indent=2, ensure_ascii=False)
            print("PROBE RESULT:", json.dumps(probe_res, ensure_ascii=False)[:2500], flush=True)

            # Let BoatEntity run ~1.5 seconds of FixedUpdate
            time.sleep(1.5)
            boat_check_cs = r"""
var boatGo = Game.ActiveScene?.Directory?.FindByName( "ProbeBoat" )?.FirstOrDefault();
if ( boatGo == null ) return "BOAT NOT FOUND";
var boat = boatGo.Components.GetAll().FirstOrDefault( c => c.GetType().FullName == "BoatyFight.BoatEntity" );
var gridObj = boat?.GetType().GetProperty("Grid")?.GetValue(boat);
var solidCount = gridObj?.GetType().GetProperty("SolidCount")?.GetValue(gridObj);
var coarseCount = gridObj?.GetType().GetProperty("CoarseBoxCount")?.GetValue(gridObj);
var dryMass = gridObj?.GetType().GetProperty("DryMass")?.GetValue(gridObj);
var waterCells = boat?.GetType().GetProperty("TotalWaterCells")?.GetValue(boat);
var submerged = boat?.GetType().GetProperty("WasSubmerged")?.GetValue(boat);
var topoRev = boat?.GetType().GetProperty("TopologyRev")?.GetValue(boat);
return new {
    worldPos = boatGo.WorldPosition.ToString(),
    worldRot = boatGo.WorldRotation.ToString(),
    solidCount,
    coarseCount,
    dryMass,
    totalWater = waterCells,
    submerged,
    topoRev
};
"""
            boat_path = os.path.join(OUT_DIR, "probe_boat.cs")
            with open(boat_path, "w", encoding="utf-8") as f:
                f.write(boat_check_cs)
            boat_res = client.call_tool("call_tool", {"name": "run_csharp", "arguments": {"path": boat_path}})
            with open(os.path.join(OUT_DIR, "probe_boat_result.json"), "w", encoding="utf-8") as f:
                json.dump(boat_res, f, indent=2, ensure_ascii=False)
            print("BOAT CHECK:", json.dumps(boat_res, ensure_ascii=False)[:1000], flush=True)

            # Read console errors during play mode
            play_console = client.call_tool("read_console", {"limit": 100, "minimumLevel": "Info"})
            with open(os.path.join(OUT_DIR, "play_console.json"), "w", encoding="utf-8") as f:
                json.dump(play_console, f, indent=2, ensure_ascii=False)

            # Stop play mode cleanly
            client.call_tool("call_tool", {"name": "play_stop", "arguments": {}})
            print("PLAY STOPPED.", flush=True)
        else:
            print("SKIPPING play mode because compile failed.", flush=True)
    finally:
        print("Closing sbox-cli...", flush=True)
        client.close()


if __name__ == "__main__":
    main()
