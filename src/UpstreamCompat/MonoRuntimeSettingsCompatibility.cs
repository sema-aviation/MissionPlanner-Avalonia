// MissionPlanner.Utilities.Settings checks Type.GetType("Mono.Runtime") != null to select
// user-writable directories on Unix. Under .NET 10 CoreCLR this marker keeps Unix paths writable
// without modifying the pinned upstream submodule.
namespace Mono {
  internal sealed class Runtime {
  }
}
