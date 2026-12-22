using System.IO.Compression;
using System.Xml.Linq;

/// <summary>全 OS で同じ配布候補を確認する。リポジトリ直下から実行する。</summary>
internal static class PackageContents
{
  public static void Verify(string commit)
  {
    const string directory = "artifacts/packages";
    var version = XDocument.Load("Directory.Build.props").Descendants("Version").Single().Value;
    string[] ids = ["Denbun", "Denbun.Emulator", "Denbun.WebUI"];
    if (Directory.GetFiles(directory, "*.nupkg").Length != ids.Length)
    {
      throw new InvalidDataException($"{directory} には配布候補の 3 パッケージだけを置いてください。");
    }

    foreach (var id in ids)
    {
      using var archive = ZipFile.OpenRead(Path.Combine(directory, $"{id}.{version}.nupkg"));
      using var manifest = Open($"{id}.nuspec");
      var root = XDocument.Load(manifest).Root!;
      var ns = root.Name.Namespace;
      var metadata = root.Element(ns + "metadata")!;
      var readme = id == "Denbun.WebUI" ? "PACKAGE.md" : "README.md";
      Check("id", id);
      Check("version", version);
      Check("license", "MIT");
      Check("readme", readme);
      Check("icon", "icon.png");
      if ((string?)metadata.Element(ns + "repository")?.Attribute("commit") != commit)
      {
        throw new InvalidDataException($"{id} の作成元が {commit} と一致しません。");
      }

      CheckText(readme, Path.Combine("src", id, readme));
      CheckText("LICENSE", "LICENSE");
      using var icon = Open("icon.png");
      using var buffer = new MemoryStream();
      icon.CopyTo(buffer);
      if (!buffer.ToArray().SequenceEqual(File.ReadAllBytes("assets/icon.png")))
      {
        throw new InvalidDataException($"{id} のアイコンが一致しません。");
      }

      CheckLibrary("net10.0");
      if (id != "Denbun.WebUI")
      {
        CheckLibrary("netstandard2.0");
      }
      Console.WriteLine($"{id} {version} ({commit})");

      Stream Open(string name) => archive.GetEntry(name)?.Open()
          ?? throw new InvalidDataException($"{id} に {name} がありません。");

      void Check(string name, string expected)
      {
        if ((string?)metadata.Element(ns + name) != expected)
        {
          throw new InvalidDataException($"{id} の {name} が {expected} と一致しません。");
        }
      }

      void CheckText(string name, string file)
      {
        using var reader = new StreamReader(Open(name));
        if (reader.ReadToEnd().ReplaceLineEndings() != File.ReadAllText(file).ReplaceLineEndings())
        {
          throw new InvalidDataException($"{id} の {name} と {file} が一致しません。");
        }
      }

      void CheckLibrary(string framework)
      {
        using var assembly = Open($"lib/{framework}/{id}.dll");
        using var comments = Open($"lib/{framework}/{id}.xml");
      }
    }
  }
}
