using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using AnSAM.Steam;
using Xunit;

namespace AnSAM.Tests
{
    /// <summary>
    /// Checks the native declarations only. No client is created: that would attach to a running Steam.
    /// </summary>
    public class SteamClientTests
    {
        [Fact]
        public void NativeBoolReturns_AreMarshalledAsOneByte()
        {
            const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var natives = typeof(SteamClient).GetMethods(all).Where(m => m.Name.StartsWith("Steam_"))
                .Concat(typeof(SteamClient).GetNestedTypes(all)
                    .Where(t => t.IsSubclassOf(typeof(System.Delegate)))
                    .Select(t => t.GetMethod("Invoke")!))
                .Where(m => m.ReturnType == typeof(bool))
                .ToList();

            Assert.Equal(3, natives.Count);
            Assert.All(natives, m =>
                Assert.Equal(UnmanagedType.I1, m.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()?.Value));
        }
    }
}
