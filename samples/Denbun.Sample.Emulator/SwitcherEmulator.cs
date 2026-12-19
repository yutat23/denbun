using Denbun;

namespace Sample;

/// <summary>8 入力 4 出力の切替器。外部の端末と試験用クライアントで状態を共有する。</summary>
internal sealed class SwitcherEmulator
{
  private readonly object _gate = new();
  private readonly EmulatorStateFile<int[]> _file;
  private int[] _routing;

  public SwitcherEmulator(DenbunServer server, string path)
  {
    _file = new(path);
    _routing = _file.Load() ?? [1, 2, 3, 4];
    if (_routing.Length != 4 || _routing.Any(input => input is < 1 or > 8))
    {
      throw new InvalidDataException($"切替状態を復元できません。保存ファイルの内容を確認してください。{path}");
    }

    Device = new DeviceEmulator(server, (_, frame, _) => Task.FromResult(Respond(frame.Text)),
        invalidReply: Reply.Raw("XXX;YYY;"), isOperation: frame => IsSwitch(frame.Text));
    ShowRouting();
  }

  public DeviceEmulator Device { get; }

  // 自動割り当てでは、同時に起動した別の機器や以前の試験と保存先を共有しない。
  public static string DefaultStateFileName(int port)
      => port == 0 ? $"routing-{Guid.NewGuid():N}.json" : $"routing-{port}.json";

  private static bool IsSwitch(string text) => text is ['X', >= '1' and <= '4', '=', >= '1' and <= '8'];

  private Reply Respond(string command)
  {
    lock (_gate)
    {
      if (command == "P")
      {
        return Reply.Text(string.Join(";", _routing)).WithOutcome(RequestOutcome.Succeeded);
      }

      if (!IsSwitch(command))
      {
        return Reply.Text("", command.StartsWith('X') ? "!" : "?").WithOutcome(RequestOutcome.Rejected);
      }

      // 保存に失敗したときは表示も現在値も変えない。返信を落としたときは実行結果が残る。
      int[] next = [.. _routing];
      next[command[1] - '1'] = command[3] - '0';
      _file.Save(next);
      _routing = next;
      ShowRouting();
      return Reply.Text("").WithOutcome(RequestOutcome.Succeeded);
    }
  }

  private void ShowRouting()
      => Device.StateSummary = string.Join("　", _routing.Select((input, i) => $"出力{i + 1} ← 入力{input}"));
}
