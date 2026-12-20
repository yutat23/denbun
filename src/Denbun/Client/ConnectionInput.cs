namespace Denbun;

/// <summary>
/// 初期化・登録から引き継いだ受信データと通常の電文を区別し、未完電文の期限と公開範囲を管理する。
/// </summary>
internal sealed class ConnectionInput(FrameDecoder decoder, ClientMonitor monitor, bool hideInitialFrames, bool suppressMessageContent)
{
  private int _initialBytes;
  private long _number;
  private FrameAssemblyMonitor? _assembly;

  public PendingFrame? Pending => decoder.Pending;
  public int Buffered => decoder.Buffered;
  public string? IncompleteData => hideInitialFrames && _initialBytes > 0 ? null : decoder.GetIncompleteData();

  // サーバーでは Connection の作成後に端末登録を読むため、通常受信を開始する時点で未読分を数える。
  public void Begin(long number, FrameAssemblyMonitor? assembly)
  {
    _number = number;
    _assembly = assembly;
    _initialBytes = decoder.Buffered;
  }

  public void Append(byte[] buffer, int count) => decoder.Append(buffer, count);

  public void ClearPending() => decoder.ClearPending();

  public void UpdatePending(int appended)
  {
    _assembly?.Observe(decoder.Buffered, appended);
    if (!hideInitialFrames || _initialBytes == 0)
    {
      decoder.UpdatePending(appended, suppressMessageContent);
    }
  }

  /// <summary>初期化や登録と一緒に届いた電文を区別する。非公開の電文は記録せず null にする。</summary>
  public bool TryReadFrame(int appended, out Frame? frame, out bool continued)
  {
    frame = null;
    continued = false;
    if (decoder.Buffered > appended)
    {
      // 長い終端の続きなどは次の電文に含めない。同じ読み取りで届いた通常の応答まで除外しないため。
      var before = decoder.Buffered;
      var ready = decoder.SkipLeading();
      _initialBytes = Math.Max(0, _initialBytes - (before - decoder.Buffered));
      if (!ready)
      {
        return false;
      }

      continued = decoder.Buffered > appended;
    }

    var initial = _initialBytes > 0;
    var buffered = decoder.Buffered;
    try
    {
      if (!decoder.TryRead(_number, out var read))
      {
        return false;
      }

      if (_assembly?.Finish() == false)
      {
        return false;
      }

      if (initial)
      {
        var consumed = buffered - decoder.Buffered;
        _initialBytes = Math.Max(0, _initialBytes - consumed);
        if (hideInitialFrames)
        {
          monitor.HiddenFrame(consumed);
          return true;
        }
      }

      frame = read;
      return true;
    }
    catch (FramingException) when (initial && hideInitialFrames)
    {
      // 元の例外は、長さを読む処理が受信内容を含めて投げたものかもしれないので残さない
      throw new FramingException("Could not frame data received during connection initialization.");
    }
  }
}
