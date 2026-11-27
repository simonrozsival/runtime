using System;
using Mono.Linker.Tests.Cases.Advanced;
using Mono.Linker.Tests.Cases.Expectations.Assertions;
using Mono.Linker.Tests.Cases.Expectations.Metadata;

[assembly: KeptAttributeAttribute(typeof(TypeCheckRemovalLateInstantiation.GuardAttribute))]
[assembly: TypeCheckRemovalLateInstantiation.Guard]

namespace Mono.Linker.Tests.Cases.Advanced
{
    // The guard type is only instantiated when the assembly level attributes are processed, after all the methods which
    // the guarded code calls are marked, so the code which becomes reachable only marks an interface, whose
    // implementations have to be processed after it
    [SetupCompileArgument("/optimize+")]
    public class TypeCheckRemovalLateInstantiation
    {
        public static void Main()
        {
            object implementation = new Implementation();
            Use(implementation);
            Use(typeof(GuardAttribute));
            Guarded(null, implementation);
        }

        [Kept]
        static void Guarded(object o, object implementation)
        {
            if (o is GuardAttribute)
                Use((IOnlyUsedInGuardedCode)implementation);
        }

        [Kept]
        static void Use(object o) { }

        [Kept]
        [KeptMember(".ctor()")]
        [KeptBaseType(typeof(Attribute))]
        public class GuardAttribute : Attribute
        {
        }

        [Kept]
        interface IOnlyUsedInGuardedCode
        {
        }

        [Kept]
        [KeptMember(".ctor()")]
        [KeptInterface(typeof(IOnlyUsedInGuardedCode))]
        class Implementation : IOnlyUsedInGuardedCode
        {
        }
    }
}
