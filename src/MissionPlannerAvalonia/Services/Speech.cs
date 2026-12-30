using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using MissionPlanner.Utilities;

namespace MissionPlannerAvalonia.Services;

public static class Speech {
  private const int _maxQueuedUtterances = 8;
  private static readonly object _sync = new();
  private static readonly Queue<string> _queue = new();
  private static Process? _current;
  private static bool _draining;

  public static bool Enabled { get; set; }

  public static ISpeech Adapter { get; } = new UpstreamSpeechAdapter();

  private sealed class UpstreamSpeechAdapter : ISpeech {
    public bool speechEnable {
      get => Enabled;
      set => Enabled = value;
    }

    public bool IsReady {
      get {
        lock (_sync) {
          return !_draining && _queue.Count == 0;
        }
      }
    }

    public void SpeakAsync(string text) => Speak(text);

    public void SpeakAsyncCancelAll() => Stop();
  }

  public static void Speak(string text) {
    if (!Enabled || string.IsNullOrWhiteSpace(text)) {
      return;
    }
    string cleaned = text.Trim();
    lock (_sync) {
      if (_queue.Count >= _maxQueuedUtterances) {
        _queue.Dequeue();
      }
      _queue.Enqueue(cleaned);
      if (_draining) {
        return;
      }
      _draining = true;
    }
    _ = Task.Run(DrainLoop);
  }

  public static void Stop() {
    Process? active;
    lock (_sync) {
      _queue.Clear();
      active = _current;
      _current = null;
    }
    KillAndDispose(active);
  }

  private static void DrainLoop() {
    while (true) {
      string next;
      lock (_sync) {
        if (!Enabled || _queue.Count == 0) {
          _draining = false;
          return;
        }
        next = _queue.Dequeue();
      }

      try {
        SpeakBlocking(next);
      } catch {
      }
    }
  }

  private static void SpeakBlocking(string text) {
    if (OperatingSystem.IsMacOS()) {
      RunWait("say", new[] { "--", text }, stdin: null, env: null);
    } else if (OperatingSystem.IsLinux()) {
      if (!RunWait("spd-say", new[] { "-w", "--", text }, stdin: null, env: null)) {
        // Pass utterance via stdin — never interpolate into /bin/bash -c.
        RunWait("festival", new[] { "--tts" }, stdin: text + "\n", env: null);
      }
    } else if (OperatingSystem.IsWindows()) {
      // Pass utterance via environment variable — never interpolate into PowerShell -Command.
      const string ps =
          "Add-Type -AssemblyName System.Speech; "
          + "$s = New-Object System.Speech.Synthesis.SpeechSynthesizer; "
          + "$s.Speak($env:MP_SPEECH_TEXT); $s.Dispose()";
      RunWait(
          "powershell",
          new[] { "-NoProfile", "-NonInteractive", "-Command", ps },
          stdin: null,
          env: ("MP_SPEECH_TEXT", text));
    }
  }

  private static bool RunWait(string file, string[] args, string? stdin, (string Key, string Value)? env) {
    var psi = new ProcessStartInfo(file) {
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardInput = stdin != null,
    };
    foreach (var a in args) {
      psi.ArgumentList.Add(a);
    }
    if (env is { } kv) {
      psi.Environment[kv.Key] = kv.Value;
    }

    Process? proc;
    try {
      proc = Process.Start(psi);
    } catch {
      return false;
    }
    if (proc == null) {
      return false;
    }

    lock (_sync) {
      _current = proc;
    }
    try {
      if (stdin != null) {
        proc.StandardInput.Write(stdin);
        proc.StandardInput.Close();
      }
      proc.WaitForExit(15000);
      return proc.ExitCode == 0;
    } catch {
      return false;
    } finally {
      lock (_sync) {
        if (ReferenceEquals(_current, proc)) {
          _current = null;
        }
      }
      KillAndDispose(proc);
    }
  }

  private static void KillAndDispose(Process? proc) {
    if (proc == null) {
      return;
    }
    try {
      if (!proc.HasExited) {
        proc.Kill(entireProcessTree: true);
      }
    } catch {
    }
    try {
      proc.Dispose();
    } catch {
    }
  }
}
