using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace Denbun;

/// <summary>
/// 機器の状態を JSON で保存・復元する。1 ファイルは 1 台で使う。更新中の状態を渡さないよう、機器側で同期する。
/// </summary>
/// <typeparam name="T">DataContractJsonSerializer で読み書きできる状態。例は int[]。</typeparam>
public sealed class EmulatorStateFile<T>(string path) where T : class
{
  private readonly string _path = Path.GetFullPath(path);

  /// <summary>未保存なら null。読めない場合は初期値で上書きせず、例外を返す。</summary>
  public T? Load()
  {
    try
    {
      using var stream = File.OpenRead(_path);
      return new DataContractJsonSerializer(typeof(T)).ReadObject(stream) as T
          ?? throw new SerializationException("The device state is empty.");
    }
    catch (FileNotFoundException)
    {
      return null;
    }
    catch (DirectoryNotFoundException)
    {
      return null;
    }
  }

  /// <summary>同じディレクトリの一時ファイルへ書き終えてから置き換える。</summary>
  public void Save(T state)
  {
    if (state is null)
    {
      throw new ArgumentNullException(nameof(state));
    }

    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
    var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
      using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        new DataContractJsonSerializer(typeof(T)).WriteObject(stream, state);
      }

      if (File.Exists(_path))
      {
        File.Replace(temp, _path, null);
      }
      else
      {
        File.Move(temp, _path);
      }
    }
    finally
    {
      File.Delete(temp);
    }
  }
}
