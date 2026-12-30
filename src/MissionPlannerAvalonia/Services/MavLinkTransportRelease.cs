using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MissionPlanner;
using MissionPlanner.Comms;

namespace MissionPlannerAvalonia.Services;

/// <summary>
/// Releases a MAVLink transport without blocking the UI thread or ThreadPool when an unplugged
/// USB/serial driver hangs inside OS Close().
/// </summary>
public sealed class MavLinkTransportRelease {
  private readonly object _sync = new();
  private ICommsSerial? _stream;
  private Task<bool>? _release;

  public Task<bool> Begin(MAVLinkInterface link) {
    ArgumentNullException.ThrowIfNull(link);
    lock (_sync) {
      ICommsSerial? current = link.BaseStream;
      if (ReferenceEquals(current, ClosedMavLinkTransport.Instance)) {
        return _release ?? Task.FromResult(true);
      }
      if (_stream == current && _release != null) {
        return _release;
      }

      link.giveComport = false;
      MissionPlanner.Utilities.TerrainFollow? terrain = link.Terrain;
      link.Terrain = null;
      ICommsSerial? stream = MavLinkBaseStreamAccess.Detach(
          link, current, ClosedMavLinkTransport.Instance);
      _stream = stream;
      _release = Task.Factory.StartNew(
          () => Release(stream, terrain),
          CancellationToken.None,
          TaskCreationOptions.LongRunning,
          TaskScheduler.Default);
      return _release;
    }
  }

  public async Task<bool> WaitForCurrentAsync(
      MAVLinkInterface link,
      TimeSpan timeout,
      CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(link);
    if (timeout <= TimeSpan.Zero) {
      throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    ICommsSerial? current = link.BaseStream;
    Task<bool>? release;
    lock (_sync) {
      if (ReferenceEquals(current, ClosedMavLinkTransport.Instance)) {
        release = _release;
      } else {
        release = _stream == current ? _release : null;
      }
    }
    if (release == null) {
      if (!IsOpen(current)) {
        return true;
      }
      release = Begin(link);
    }

    try {
      return await release.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
    } catch (TimeoutException) {
      return false;
    }
  }

  /// <summary>
  /// Releases a standalone <see cref="ICommsSerial"/> (e.g. GPS RTK or antenna tracker port)
  /// on a dedicated thread so a hung USB serial Close() cannot block UI or ThreadPool threads.
  /// </summary>
  public static Task<bool> ReleaseStream(ICommsSerial? stream) {
    if (stream == null) {
      return Task.FromResult(true);
    }
    return Task.Factory.StartNew(
        () => Release(stream, null),
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default);
  }

  private static bool Release(
      ICommsSerial? stream,
      MissionPlanner.Utilities.TerrainFollow? terrain) {
    try {
      terrain?.UnSub();
    } catch {
    }
    if (stream == null) {
      return true;
    }
    try {
      if (IsOpen(stream)) {
        stream.Close();
      }
    } catch {
    }
    try {
      stream.Dispose();
    } catch {
    }
    return !IsOpen(stream);
  }

  private static bool IsOpen(ICommsSerial? stream) {
    try {
      return stream?.IsOpen == true;
    } catch {
      return false;
    }
  }

  private static class MavLinkBaseStreamAccess {
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_baseStream")]
    private static extern ref ICommsSerial? GetField(MAVLinkInterface link);

    internal static ICommsSerial? Detach(
        MAVLinkInterface link, ICommsSerial? expected, ICommsSerial replacement) {
      try {
        ref ICommsSerial? field = ref GetField(link);
        Interlocked.CompareExchange(ref field, replacement, expected);
      } catch {
      }
      return expected;
    }
  }

  private sealed class ClosedMavLinkTransport : ICommsSerial {
    internal static ClosedMavLinkTransport Instance { get; } = new();

    private ClosedMavLinkTransport() { }

    public Stream BaseStream => Stream.Null;
    public int BaudRate { get; set; }
    public int BytesToRead => 0;
    public int BytesToWrite => 0;
    public int DataBits { get; set; }
    public bool DtrEnable { get; set; }
    public bool IsOpen => false;
    public string PortName { get; set; } = "";
    public int ReadBufferSize { get; set; }
    public int ReadTimeout { get; set; }
    public bool RtsEnable { get; set; }
    public int WriteBufferSize { get; set; }
    public int WriteTimeout { get; set; }

    public void Close() { }
    public void DiscardInBuffer() { }
    public void Dispose() { }
    public void Open() => throw new IOException("The MAVLink transport has been detached.");
    public int Read(byte[] buffer, int offset, int count) => 0;
    public int ReadByte() => -1;
    public int ReadChar() => -1;
    public string ReadExisting() => "";
    public string ReadLine() => "";
    public void Write(string text) => throw new IOException("The MAVLink transport is closed.");
    public void Write(byte[] buffer, int offset, int count) =>
        throw new IOException("The MAVLink transport is closed.");
    public void WriteLine(string text) => throw new IOException("The MAVLink transport is closed.");
    public void toggleDTR() { }
  }
}
