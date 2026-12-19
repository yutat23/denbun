using System.Collections.Concurrent;
using System.Text;

namespace Denbun.Tests.Faults;

/// <summary>切り出した電文が、どの接続の何回目の読み取りで届いたか。</summary>
internal sealed record DecodedFrame(int Decoder, int Read, string Text);

/// <summary>
/// 実際の切り出し方に処理を任せながら、読み取りの単位を記録する。
/// TCP では 1 回の書き込みが 1 回の読み取りになるとは限らないので、同じ読み取りで届いたことを試験で確かめるのに使う。
/// </summary>
internal sealed class RecordingFraming(Framing inner) : Framing
{
  private readonly ConcurrentQueue<DecodedFrame> _frames = new();
  private int _decoders;

  public IReadOnlyList<DecodedFrame> Frames => [.. _frames];

  public override bool CanSendText => inner.CanSendText;

  internal override byte[] Encode(string text, string? terminator = null) => inner.Encode(text, terminator);

  internal override byte[] EncodeRaw(string data) => inner.EncodeRaw(data);

  internal override string Describe(byte[] data) => inner.Describe(data);

  internal override Encoding TextEncoding => inner.TextEncoding;

  public override int MaxFrameBytes => inner.MaxFrameBytes;

  public override string? SendTerminator => inner.SendTerminator;

  public override IReadOnlyList<string> ReceiveTerminators => inner.ReceiveTerminators;

  internal override FrameDecoder CreateDecoder() => new Decoder(this, inner.CreateDecoder(), Interlocked.Increment(ref _decoders));

  private sealed class Decoder(RecordingFraming owner, FrameDecoder inner, int id) : FrameDecoder
  {
    private int _reads;

    public override void Append(byte[] data, int count)
    {
      _reads++;
      inner.Append(data, count);
    }

    public override bool TryRead(long connectionNumber, out Frame frame)
    {
      if (!inner.TryRead(connectionNumber, out frame))
      {
        return false;
      }

      owner._frames.Enqueue(new DecodedFrame(id, _reads, frame.Text));
      return true;
    }

    public override bool SkipLeading() => inner.SkipLeading();

    internal override ReadOnlySpan<byte> BufferedData => inner.BufferedData;

    public override int Buffered => inner.Buffered;

    public override byte[] TakeRemaining() => inner.TakeRemaining();

    public override string? GetIncompleteData() => inner.GetIncompleteData();
  }
}
