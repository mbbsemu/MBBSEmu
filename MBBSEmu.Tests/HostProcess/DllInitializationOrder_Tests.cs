using FluentAssertions;
using MBBSEmu.HostProcess;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MBBSEmu.Tests.HostProcessTests
{
    public class DllInitializationOrder_Tests
    {
        private static List<string> Order(params (string Name, string[] Imports)[] dlls)
        {
            var list = dlls.Select(d => (d.Name, (IEnumerable<string>)d.Imports)).ToList();
            return MbbsHost.DllInitializationOrder(list).Select(i => dlls[i].Name).ToList();
        }

        [Fact]
        public void DependenciesInitializeBeforeTheirImporters()
        {
            // MAIN imports A and B; A and B both import C (C is loaded once, after A)
            var order = Order(
                ("MAIN.DLL", new[] { "A.DLL", "B.DLL", "KERNEL32.dll" }),
                ("A.DLL", new[] { "c.dll" }),
                ("C.DLL", new string[0]),
                ("B.DLL", new[] { "C" }));

            order.Should().HaveCount(4);
            order.IndexOf("C.DLL").Should().BeLessThan(order.IndexOf("A.DLL"));
            order.IndexOf("C.DLL").Should().BeLessThan(order.IndexOf("B.DLL"));
            order.Last().Should().Be("MAIN.DLL");
        }

        [Fact]
        public void ImportCycle_StillInitializesEveryDllOnce()
        {
            var order = Order(("MAIN.DLL", new[] { "A.DLL" }), ("A.DLL", new[] { "MAIN.DLL" }));
            order.Should().BeEquivalentTo(new[] { "MAIN.DLL", "A.DLL" });
            order.Last().Should().Be("MAIN.DLL");
        }
    }
}
