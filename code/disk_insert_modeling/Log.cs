// Log.cs
// ------
// Timestamped logging to the console and to a run log file (once its folder is known).

using System;
using System.Collections.Generic;
using System.IO;
using SolidWorks.Interop.sldworks;

namespace DiskInsertTool
{
    public static class Log
    {
        static readonly List<string> _buffer = new List<string>();
        static string _path;

        public static string FilePath => _path;

        public static void SetFolder(string folder)
        {
            Directory.CreateDirectory(folder);
            _path = Path.Combine(folder, $"disk_insert_run_log_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
            if (_buffer.Count > 0)
            {
                File.AppendAllLines(_path, _buffer);
                _buffer.Clear();
            }
        }

        public static void Info(string msg)
        {
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {msg}";
            Console.WriteLine(line);
            Console.Out.Flush();
            if (_path != null)
            {
                try { File.AppendAllText(_path, line + System.Environment.NewLine); }
                catch { /* never let logging break the run */ }
            }
            else
            {
                _buffer.Add(line);
            }
        }

        public static void Error(string msg) => Info("ERROR: " + msg);

        public static void Definition(string label, Feature feature)
        {
            foreach (var line in SwSession.DescribeFeatureData(feature))
                Info(label + " def: " + line.Trim());
        }
    }
}