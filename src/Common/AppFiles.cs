using System;
using System.IO;
using System.Reflection;

namespace NetDeamon;

/// <summary>Where an app keeps its own files (DBs): next to its assembly, i.e. in its plugin folder with its YAML.</summary>
public static class AppFiles
{
  /// <summary>
  /// The full path of an app's file: a relative location lies in the app assembly's folder
  /// (deployed: <c>apps/plugins/&lt;Name&gt;/</c>), an absolute one stays as it is.
  /// </summary>
  /// <param name="location">The configured location (e.g. <c>heating_test.db</c>).</param>
  /// <param name="app">The app's assembly.</param>
  /// <returns>The full path.</returns>
  public static string PathOf(string location, Assembly app) =>
    Path.IsPathRooted(location) ? location
      : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(app.Location) ?? AppContext.BaseDirectory, location));

  /// <summary>
  /// Writes a file so a power cut leaves either the old or the new content, never a torn one: written to
  /// <c>&lt;path&gt;.tmp</c>, flushed to disk, then moved over the file in one step.
  /// </summary>
  /// <param name="path">The file.</param>
  /// <param name="text">The content.</param>
  public static void WriteAtomic(string path, string text)
  {
    string tmp = path + ".tmp";
    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
    using (var w = new StreamWriter(fs))
    {
      w.Write(text);
      w.Flush();
      fs.Flush(flushToDisk: true);
    }
    File.Move(tmp, path, overwrite: true);
  }
}
