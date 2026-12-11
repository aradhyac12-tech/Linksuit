namespace LinkSuite.Service.Plugins;

/// <summary>
/// OPT-IN, UNVERIFIED Opus path — isolated here on purpose so the rest of
/// MicPlugin never touches Concentus unless you turn MicPlugin.UseOpus on.
///
/// Why this is isolated rather than wired by default: the exact C# API
/// surface (constructor overloads, member names like `Lookahead` vs
/// `GetLookahead()`) varies across Concentus package versions, and this
/// was written without the ability to actually restore the package and
/// compile/run it here. Before setting MicPlugin.UseOpus = true:
///   1. `dotnet restore` and check IntelliSense/compiler errors on the
///      `Concentus.Structs.OpusEncoder` calls below — fix member names to
///      match what actually resolves.
///   2. Confirm GetPreSkip's source (`Lookahead` property, or an
///      `OPUS_GET_LOOKAHEAD`-style ctl call) against the installed version.
///   3. Test against OpusAudioPlayer.kt on a real phone — see that file's
///      header for the matching caveat on the decode side.
/// Until then, MicPlugin ships PCM by default, which needs none of this.
/// </summary>
public class OpusMicEncoder : IDisposable
{
    private readonly object _encoder;
    private readonly int _frameSamples;

    public OpusMicEncoder(int sampleRate, int channels)
    {
        _frameSamples = sampleRate / 50; // 20ms
        // Uncomment once verified against your restored Concentus version:
        // _encoder = new Concentus.Structs.OpusEncoder(sampleRate, channels,
        //     Concentus.Enums.OpusApplication.OPUS_APPLICATION_VOIP);
        throw new NotSupportedException(
            "OpusMicEncoder is an unverified opt-in path — see this file's header. " +
            "Wire the Concentus call above once confirmed, then remove this throw.");
    }

    public byte[]? EncodeFrame(short[] pcm)
    {
        // var buffer = new byte[4000];
        // var encoder = (Concentus.Structs.OpusEncoder)_encoder;
        // var length = encoder.Encode(pcm, 0, _frameSamples, buffer, 0, buffer.Length);
        // return buffer[..length];
        throw new NotSupportedException("See constructor comment.");
    }

    public static int GetPreSkip(int sampleRate)
    {
        // return ((Concentus.Structs.OpusEncoder)probe).Lookahead; // verify member name
        throw new NotSupportedException("See constructor comment.");
    }

    public void Dispose() { }
}
