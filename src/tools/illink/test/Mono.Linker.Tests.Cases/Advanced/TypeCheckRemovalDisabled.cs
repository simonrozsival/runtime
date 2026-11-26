using Mono.Linker.Tests.Cases.Expectations.Assertions;
using Mono.Linker.Tests.Cases.Expectations.Metadata;

namespace Mono.Linker.Tests.Cases.Advanced
{
    [SetupCompileArgument("/optimize+")]
    [SetupLinkerArgument("--disable-opt", "unusedtypechecks")]
    class TypeCheckRemovalDisabled
    {
        public static void Main()
        {
            TestTypeCheckKept_1(null);
            TestGuardedCodeKept(null);
        }

        [Kept]
        static void TestTypeCheckKept_1(object o)
        {
            if (o is C1)
                return;
        }

        [Kept]
        static void TestGuardedCodeKept(object o)
        {
            if (o is C2)
                C2Guarded.Run();
        }

        [Kept]
        public class C1
        {
        }

        [Kept]
        public class C2
        {
        }

        [Kept]
        static class C2Guarded
        {
            [Kept]
            public static void Run() { }
        }
    }
}
