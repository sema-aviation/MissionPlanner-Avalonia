using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MoonSharp.Interpreter;

namespace MissionPlannerAvalonia.Services;

public class LuaScriptHost {
  private readonly object _ctsLock = new();
  private CancellationTokenSource? _cts;
  private int _running;

  public event Action<string>? Output;

  public bool IsRunning => Volatile.Read(ref _running) != 0;

  public Task RunFileAsync(string path) {
    var code = File.ReadAllText(path);
    return RunAsync(code);
  }

  public Task RunAsync(string code) {
    if (Interlocked.Exchange(ref _running, 1) != 0) {
      Emit("Script already running.");
      return Task.CompletedTask;
    }

    var cts = new CancellationTokenSource();
    lock (_ctsLock) {
      _cts = cts;
    }
    var token = cts.Token;

    return Task.Run(() => {
      try {
        // Strict soft sandbox: disables OS_System (os.execute/remove), IO (io.open/popen),
        // LoadMethods (dofile/loadfile), and Debug modules.
        var script = new Script(CoreModules.Preset_SoftSandbox);
        script.Options.DebugPrint = s => Emit(s);
        RegisterGlobals(script, token);
        var result = script.DoString(code);
        if (result != null && result.Type != DataType.Nil && result.Type != DataType.Void) {
          Emit(result.ToPrintString());
        }
        Emit("Script finished.");
      } catch (OperationCanceledException) {
        Emit("Script aborted.");
      } catch (InterpreterException ex) {
        Emit("Lua error: " + ex.DecoratedMessage);
      } catch (Exception ex) {
        Emit("Error: " + ex.Message);
      } finally {
        Volatile.Write(ref _running, 0);
        lock (_ctsLock) {
          if (ReferenceEquals(_cts, cts)) {
            _cts = null;
          }
        }
        cts.Dispose();
      }
    });
  }

  public void Abort() {
    lock (_ctsLock) {
      try {
        _cts?.Cancel();
      } catch (ObjectDisposedException) {
      }
    }
  }

  private void RegisterGlobals(Script script, CancellationToken token) {
    try {
      UserData.RegisterType<MissionPlanner.CurrentState>();
    } catch {
    }
    try {
      var comPort = AppState.comPort;
      script.Globals["cs"] = comPort.MAV.cs;
    } catch (Exception ex) {
      Emit("Vehicle telemetry binding unavailable: " + ex.Message);
    }
    script.Globals["mp_should_abort"] = (Func<bool>)(() => token.IsCancellationRequested);
    script.Globals["mp_check_abort"] = (Action)(() => {
      if (token.IsCancellationRequested) {
        throw new OperationCanceledException(token);
      }
    });
  }

  private void Emit(string text) {
    Output?.Invoke(text);
  }
}
