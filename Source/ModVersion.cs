// Version, title and author of the mod: Windows shows them in the properties of the dll, the mod writes the number in the game log
// and in the title of its panel.
// The version of the assembly itself stays 0.0.0.0 on purpose: the PO and IMT integrations are compiled against it.
using System.Reflection;

[assembly: AssemblyTitle("More FPS")]
[assembly: AssemblyProduct("More FPS")]
[assembly: AssemblyDescription("Size culling and multi-core occlusion culling for Cities: Skylines")]
[assembly: AssemblyCompany("Andrea Ghirardi")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Andrea Ghirardi, MIT license")]
[assembly: AssemblyFileVersion(MoreFPS.ModVersion.Number + ".0.0")]
[assembly: AssemblyInformationalVersion(MoreFPS.ModVersion.Number)]

namespace MoreFPS
{
    public static class ModVersion
    {
        // 0.<revision>
        public const string Number = "0.39";
    }
}
