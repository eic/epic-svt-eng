$src = @'
using System;
using System.Reflection;
class P {
  static void Main() {
    var asm = Assembly.LoadFile(@"C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS\api\redist\SolidWorks.Interop.sldworks.dll");
    foreach (var name in new string[] { "SolidWorks.Interop.sldworks.IBody2", "SolidWorks.Interop.sldworks.IModelDocExtension" }) {
      var t = asm.GetType(name);
      if (t == null) { Console.WriteLine("missing " + name); continue; }
      Console.WriteLine("=== " + name + " ===");
      foreach (var m in t.GetMethods()) {
        var n = m.Name.ToLower();
        if (n.Contains("ray") || n.Contains("inside") || n.Contains("extreme")) Console.WriteLine(m.ToString());
      }
    }
  }
}
'@
Add-Type -TypeDefinition $src -ReferencedAssemblies @()
[P]::Main()