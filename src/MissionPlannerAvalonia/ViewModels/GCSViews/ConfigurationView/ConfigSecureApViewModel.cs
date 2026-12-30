using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MissionPlanner.Utilities;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.OpenSsl;

namespace MissionPlannerAvalonia.ViewModels.GCSViews.ConfigurationView;

public partial class ConfigSecureApViewModel : ViewModelBase {
  private const int _maxLogChars = 65536;
  private AsymmetricCipherKeyPair? _keyPair;

  [ObservableProperty]
  private string _publicKeyText = "";

  [ObservableProperty]
  private string _bootloaderPath = "";

  [ObservableProperty]
  private string _firmwarePath = "";

  [ObservableProperty]
  private string _log = "";

  internal static (string PrivateDatPath, string PublicDatPath) DeriveSiblingKeyPaths(
      string pemSavePath) {
    string dir = Path.GetDirectoryName(pemSavePath) ?? "";
    string stem = Path.GetFileNameWithoutExtension(pemSavePath);
    if (string.IsNullOrWhiteSpace(stem)) {
      stem = "key";
    }
    return (
        Path.Combine(dir, stem + "_private_key.dat"),
        Path.Combine(dir, stem + "_public_key.dat"));
  }

  private static void WritePrivateKeyFile(string path, string content) {
    File.WriteAllText(path, content);
    if (!OperatingSystem.IsWindows()) {
      try {
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
      } catch {
      }
    }
  }

  public Task GenerateKeyAsync(string pemSavePath) => Task.Run(() => GenerateKey(pemSavePath));

  public Task LoadPrivateKeyAsync(string path) => Task.Run(() => LoadPrivateKey(path));

  public Task SignBootloaderAsync(string binPath) => Task.Run(() => SignBootloader(binPath));

  public Task SignFirmwareAsync(string apjPath) => Task.Run(() => SignFirmware(apjPath));

  public void GenerateKey(string pemSavePath) {
    try {
      var pair = SignedFW.GenerateKey();

      TextWriter textWriter = new StringWriter();
      PemWriter pemWriter = new PemWriter(textWriter);
      pemWriter.WriteObject(pair);
      pemWriter.Writer.Flush();
      var privatekey = pemWriter.Writer.ToString() ?? "";

      var (privDat, pubDat) = DeriveSiblingKeyPaths(pemSavePath);
      WritePrivateKeyFile(pemSavePath, privatekey);
      WritePrivateKeyFile(privDat,
          "PRIVATE_KEYV1:" + Convert.ToBase64String(((Ed25519PrivateKeyParameters)pair.Private).GetEncoded()));
      File.WriteAllText(pubDat,
          "PUBLIC_KEYV1:" + Convert.ToBase64String(((Ed25519PublicKeyParameters)pair.Public).GetEncoded()));

      _keyPair = pair;
      var pubText = Convert.ToBase64String(((Ed25519PublicKeyParameters)pair.Public).GetEncoded());
      RunUi(() => PublicKeyText = pubText);
      AppendLog("Key generated. Protect your private key, if lost there is no method to get it back.");
    } catch (Exception ex) {
      AppendLog("Generate key failed: " + ex.Message);
    }
  }

  public void LoadPrivateKey(string path) {
    try {
      var pem = File.ReadAllText(path);
      AsymmetricCipherKeyPair pair;
      if (pem.Contains("PRIVATE_KEYV1")) {
        pem = pem.Replace("PRIVATE_KEYV1:", "");
        var keyap = Convert.FromBase64String(pem.Trim());
        pair = SignedFW.GenerateKey(keyap);
      } else {
        PemReader pr = new PemReader(new StringReader(pem));
        var obj = pr.ReadObject();
        pair = obj switch {
          AsymmetricCipherKeyPair kp when kp.Private is Ed25519PrivateKeyParameters => kp,
          Ed25519PrivateKeyParameters pk => new AsymmetricCipherKeyPair(pk.GeneratePublicKey(), pk),
          _ => throw new InvalidDataException("PEM did not contain an Ed25519 private key."),
        };
      }
      _keyPair = pair;
      var pubText = Convert.ToBase64String(((Ed25519PublicKeyParameters)pair.Public).GetEncoded());
      RunUi(() => PublicKeyText = pubText);
      AppendLog("Private key loaded.");
    } catch (Exception ex) {
      AppendLog("Load private key failed: " + ex.Message);
    }
  }

  public void SignBootloader(string binPath) {
    var pair = _keyPair;
    if (pair == null) {
      AppendLog("Load or generate a key first.");
      return;
    }
    try {
      RunUi(() => BootloaderPath = binPath);
      var ms = SignedFW.CreateSignedBL(pair, binPath);
      var outPath = Path.Combine(Path.GetDirectoryName(binPath) ?? "",
          Path.GetFileNameWithoutExtension(binPath) + "-signed.bin");
      File.WriteAllBytes(outPath, ms);
      AppendLog("Signed bootloader written: " + outPath);
    } catch (Exception ex) {
      AppendLog("Sign bootloader failed: " + ex.Message);
    }
  }

  public void SignFirmware(string apjPath) {
    var pair = _keyPair;
    if (pair == null) {
      AppendLog("Load or generate a key first.");
      return;
    }
    try {
      RunUi(() => FirmwarePath = apjPath);
      var output = SignedFW.CreateSignedAPJ(pair, apjPath);
      var outPath = Path.Combine(Path.GetDirectoryName(apjPath) ?? "",
          Path.GetFileNameWithoutExtension(apjPath) + "-signed.apj");
      File.WriteAllBytes(outPath, output);
      AppendLog("Signed firmware written: " + outPath);
    } catch (Exception ex) {
      AppendLog("Sign firmware failed: " + ex.Message);
    }
  }

  private static void RunUi(Action action) {
    if (Dispatcher.UIThread.CheckAccess()) {
      action();
    } else {
      Dispatcher.UIThread.Post(action);
    }
  }

  private void AppendLog(string line) {
    RunUi(() => {
      var next = Log + $"{DateTime.Now:HH:mm:ss}  {line}\n";
      Log = next.Length > _maxLogChars ? next[^_maxLogChars..] : next;
    });
  }
}
