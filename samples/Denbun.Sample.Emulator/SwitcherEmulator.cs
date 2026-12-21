using Denbun;

namespace Sample;

/// <summary>8 入力 4 出力の切替器。外部の端末と試験用クライアントで状態を共有する。</summary>
internal sealed class SwitcherEmulator
{
  private readonly object _gate = new();
  private readonly EmulatorStateFile<int[]> _file;
  private readonly bool _english;
  private int[] _routing;

  public SwitcherEmulator(DenbunServer server, string path, bool english = false)
  {
    _english = english;
    _file = new(path);
    _routing = _file.Load() ?? [1, 2, 3, 4];
    if (_routing.Length != 4 || _routing.Any(input => input is < 1 or > 8))
    {
      throw new InvalidDataException(english
          ? $"Could not restore routing. Check the state file: {path}"
          : $"切替状態を復元できません。保存ファイルの内容を確認してください。{path}");
    }

    Device = new DeviceEmulator(server, (_, frame, _) => Task.FromResult(Respond(frame.Text)),
        invalidReply: Reply.Raw("INCOMPLETE"), isOperation: frame => SwitcherProtocol.ParsePatch(frame.Text) is not null);
    ShowRouting();
  }

  public DeviceEmulator Device { get; }

  // 自動割り当てでは、同時に起動した別の機器や以前の試験と保存先を共有しない。
  public static string DefaultStateFileName(int port)
      => port == 0 ? $"routing-{Guid.NewGuid():N}.json" : $"routing-{port}.json";

  private Reply Respond(string command)
  {
    lock (_gate)
    {
      if (command == "ROUTES")
      {
        return Reply.Text(string.Join(',', _routing)).WithOutcome(RequestOutcome.Succeeded);
      }

      if (SwitcherProtocol.ParsePatch(command) is not { } patch)
      {
        return SwitcherProtocol.Reject(command);
      }

      // 保存に失敗したときは表示も現在値も変えない。返信を落としたときは実行結果が残る。
      int[] next = [.. _routing];
      next[patch.Output - 1] = patch.Input;
      _file.Save(next);
      _routing = next;
      ShowRouting();
      return Reply.Text("").WithOutcome(RequestOutcome.Succeeded);
    }
  }

  private void ShowRouting()
      => Device.StateSummary = _english
          ? string.Join(" · ", _routing.Select((input, i) => $"Output {i + 1} ← Input {input}"))
          : string.Join("　", _routing.Select((input, i) => $"出力{i + 1} ← 入力{input}"));
}
