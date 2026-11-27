using System;
using Mono.Linker.Tests.Cases.Expectations.Assertions;
using Mono.Linker.Tests.Cases.Expectations.Metadata;

namespace Mono.Linker.Tests.Cases.Advanced
{
    [SetupCompileArgument("/optimize+")]
    [Define("IL_ASSEMBLY_AVAILABLE")]
    [SetupCompileBefore("library.dll", new[] { "Dependencies/TypeCheckRemovalIL.il" })]
    [KeptMemberInAssembly("library.dll", "Mono.Linker.Tests.Cases.Advanced.Dependencies.KeptGuarded", "Run()")]
    class TypeCheckRemoval
    {
        public static void Main()
        {
            TestTypeCheckRemoved_1(null);
            TestTypeCheckRemoved_2<string>(null);
            TestTypeCheckRemoved_3(null, null);
            TestTypeCheckRemoved_4(null);
            TestTypeCheckRemoved_5(null);
            TestTypeCheckRemoved_6(null);

            TestTypeCheckKept_1();
            TestTypeCheckKept_2<string>(null);
            TestTypeCheckKept_3();
            TestTypeCheckKept_4(null);

            TypeCheckRemovalInExceptionFilter.Test();
            TypeCheckGuardedCode.Test(null);
#if IL_ASSEMBLY_AVAILABLE
            Mono.Linker.Tests.Cases.Advanced.Dependencies.TypeCheckRemovalIL.CgtUnWithFailingTypeCheckAsRightOperand(new object());
#endif
        }

        [Kept]
        [ExpectedInstructionSequence(new[] {
            "ldarg.0",
            "pop",
            "ldnull",
            "ldnull",
            "cgt.un",
            "call System.Void System.Console::WriteLine(System.Boolean)",
            "ret"
        })]
        static void TestTypeCheckRemoved_1(object o)
        {
            Console.WriteLine(o is T1);
        }

        [Kept]
        [ExpectedInstructionSequence(new[] {
            "ldarg.0",
            "box T",
            "pop",
            "ldnull",
            "ldnull",
            "cgt.un",
            "call System.Void System.Console::WriteLine(System.Boolean)",
            "ret"
        })]
        static void TestTypeCheckRemoved_2<T>(T o)
        {
            T local = o;
            Console.WriteLine(local is T1);
        }

        [Kept]
        [ExpectedInstructionSequence(new[] {
            "ldarg.0",
            "dup",
            "brtrue.s il_6",
            "pop",
            "ldarg.1",
            "pop",
            "ldnull",
            "ldnull",
            "cgt.un",
            "ret"
        })]
        static bool TestTypeCheckRemoved_3(object o1, object o2)
        {
            return (o1 ?? o2) is T4;
        }

        [Kept]
        [ExpectedInstructionSequence(new[] {
            "ldarg.0",
            "pop",
            "ldnull",
            "brfalse.s il_5",
            "call System.Void Mono.Linker.Tests.Cases.Advanced.TypeCheckRemoval/T6::Call()",
            "ret"
        })]
        static void TestTypeCheckRemoved_4(object o1)
        {
            if (o1 is T6)
                return;

            T6.Call();
        }

        [Kept]
        [ExpectedInstructionSequence(new[] {
            "ldarg.0",
            "pop",
            "ldnull",
            "ret"
        })]
        static object TestTypeCheckRemoved_5(object o1)
        {
            object o = o1 as T7;
            return o;
        }

        [Kept]
        [ExpectedInstructionSequence(new[] {
            "ldarg.0",
            "pop",
            "ldnull",
            "dup",
            "pop",
            "pop",
            "ldnull",
            "br.s il_9",
            "pop",
            "ldnull",
            "brfalse.s il_d",
            "ldc.i4.2",
            "ret"
        })]
        static int TestTypeCheckRemoved_6(object o)
        {
            if ((o as T8)?.Instance is T8)
            {
                return 1;
            }

            return 2;
        }

        [Kept]
        static void TestTypeCheckKept_1()
        {
            object[] o = new object[] { new T2() };
            Console.WriteLine(o[0] is T2);

            object t3 = new T3();
            Console.WriteLine(t3 is I1);
        }

        [Kept]
        static void TestTypeCheckKept_2<T>(object arg)
        {
            Console.WriteLine(arg is T);
            Console.WriteLine(arg is T[]);
        }

        [Kept]
        static bool TestTypeCheckKept_3()
        {
            object array = new T5[0];
            return array is T5[]; // Has to be true
        }

        [Kept]
        static void TestTypeCheckKept_4(object o)
        {
            Console.WriteLine(o is I2);
        }

        class T1
        {
        }

        [Kept]
        class T2
        {
            [Kept]
            public T2()
            {
            }
        }

        [Kept]
        interface I1
        {
        }

        [Kept]
        [KeptInterface(typeof(I1))]
        class T3 : I1
        {
            [Kept]
            public T3()
            {
            }
        }

        [Kept]
        interface I2
        {
        }

        class T4
        {
        }

        [Kept]
        class T5
        {
            public T5()
            {
            }
        }

        [Kept]
        class T6
        {
            public T6()
            {
            }

            [Kept]
            public static void Call()
            {

            }
        }

        class T7
        {
        }

        class T8
        {
            public object Instance;
        }

        [Kept]
        class TypeCheckRemovalInExceptionFilter
        {
            class TypeToCheckException : Exception
            {
                public int Value;
            }

            [Kept]
            [ExpectedInstructionSequence(new string[] {
                ".try",
                "ldarg.0",
                "pop",
                "ldnull",
                "pop",
                "leave.s il_13",
                ".endtry",
                ".filter",
                "pop",
                "ldnull",
                "dup",
                "pop",
                "pop",
                "ldc.i4.0",
                "br.s il_e",
                "endfilter",
                ".catch",
                "pop",
                "leave.s il_13",
                ".endcatch",
                "ret"
            })]
            static void MethodWithFilterRemovalInTry(object o)
            {
                try
                {
                    if (o is TypeToCheckException)
                    {
                    }
                }
                catch (TypeToCheckException ex) when (ex.Value == 0)
                {
                }
            }

            [Kept]
            [ExpectedInstructionSequence(new string[] {
                ".try",
                "newobj System.Void System.Object::.ctor()",
                "pop",
                "leave.s il_22",
                ".endtry",
                ".filter",
                "pop",
                "ldnull",
                "dup",
                "pop",
                "pop",
                "ldc.i4.0",
                "br.s il_10",
                "endfilter",
                ".catch",
                "pop",
                "leave.s il_22",
                ".endcatch",
                ".filter",
                "pop",
                "ldnull",
                "dup",
                "pop",
                "pop",
                "ldc.i4.0",
                "br.s il_1d",
                "endfilter",
                ".catch",
                "pop",
                "leave.s il_22",
                ".endcatch",
                "ret",
            })]
            static void MethodWithTwoFilters()
            {
                try
                {
                    new object();
                }
                catch (TypeToCheckException ex) when (ex.Value == 0)
                {
                }
                catch (TypeToCheckException ex) when (ex.Value == 1)
                {
                }
            }

            [Kept]
            public static void Test()
            {
                MethodWithFilterRemovalInTry(null);
                MethodWithTwoFilters();
            }
        }

        [Kept]
        class TypeCheckGuardedCode
        {
            [Kept]
            public static void Test(object o)
            {
                IfIs(o);
                IfIsWithDeclaration(o);
                IfIsNot(o);
                SwitchOnType(o);
                NullConditional(o);
                GuardedTryFinally(o);
                GuardedCodeInTry(o);
                LambdaInGuardedCode.Test(o);
                ValueType(o);
                InstantiatedInSameMethod(o);
                InstantiatedLater(o);
                NestedGuards(o);
                GuardedCodeInstantiatesNonGuardingType(o);
                Instantiate();
            }

            [Kept]
            [ExpectedInstructionSequence(new[] {
                "ldarg.0",
                "pop",
                "ldnull",
                "brfalse.s il_5",
                "ret"
            })]
            static void IfIs(object o)
            {
                if (o is NeverInstantiated1)
                    Guarded1.Run();
            }

            [Kept]
            [ExpectBodyModified]
            static int IfIsWithDeclaration(object o)
            {
                if (o is NeverInstantiated2 n)
                    return n.Field;

                return 0;
            }

            [Kept]
            [ExpectBodyModified]
            static void IfIsNot(object o)
            {
                if (o is not NeverInstantiated3)
                    return;

                Guarded3.Run();
            }

            [Kept]
            [ExpectBodyModified]
            static int SwitchOnType(object o)
            {
                switch (o)
                {
                    case NeverInstantiated4 n:
                        return n.Field;
                    case Instantiated4:
                        return 1;
                    default:
                        return 0;
                }
            }

            [Kept]
            [ExpectBodyModified]
            static void NullConditional(object o)
            {
                (o as NeverInstantiated5)?.Method();
            }

            [Kept]
            [ExpectBodyModified]
            static void GuardedTryFinally(object o)
            {
                if (o is NeverInstantiated6)
                {
                    try
                    {
                        Guarded6.Run();
                    }
                    finally
                    {
                        Guarded6.Cleanup();
                    }
                }
            }

            [Kept]
            [ExpectBodyModified]
            static void GuardedCodeInTry(object o)
            {
                try
                {
                    if (o is NeverInstantiated7)
                        Guarded7.Run();
                }
                catch (Exception)
                {
                }
            }

            [Kept]
            class LambdaInGuardedCode
            {
                [Kept]
                [ExpectBodyModified]
                public static void Test(object o)
                {
                    if (o is NeverInstantiated8)
                    {
                        Action a = () => Guarded8.Run();
                        a();
                    }
                }
            }

            [Kept]
            [ExpectBodyModified]
            static void ValueType(object o)
            {
                if (o is NeverInstantiatedStruct)
                    Guarded9.Run();
            }

            [Kept]
            static object InstantiatedInSameMethod(object o)
            {
                if (o is InstantiatedInSameMethodType)
                    KeptGuarded10.Run();

                return new InstantiatedInSameMethodType();
            }

            [Kept]
            static void InstantiatedLater(object o)
            {
                if (o is InstantiatedLaterType)
                    KeptGuarded11.Run();
            }

            [Kept]
            [ExpectBodyModified]
            static void NestedGuards(object o)
            {
                if (o is InstantiatedLaterType)
                {
                    KeptGuarded12.Run();
                    if (o is NeverInstantiated12)
                        Guarded12.Run();
                }
            }

            [Kept]
            static void GuardedCodeInstantiatesNonGuardingType(object o)
            {
                if (o is InstantiatedLaterType)
                    CreateNonGuardingType();

                Use(o as NonGuardingType);
            }

            [Kept]
            static void CreateNonGuardingType() => Use(new NonGuardingType());

            [Kept]
            static void Use(object o) { }

            [Kept]
            static void Instantiate() => CreateInstances();

            [Kept]
            static void CreateInstances()
            {
                new Instantiated4();
                new InstantiatedLaterType();
            }

            class NeverInstantiated1
            {
            }

            static class Guarded1
            {
                public static void Run() { }
            }

            [Kept]
            class NeverInstantiated2
            {
                public int Field;
            }

            class NeverInstantiated3
            {
            }

            static class Guarded3
            {
                public static void Run() { }
            }

            [Kept]
            class NeverInstantiated4
            {
                public int Field;
            }

            [Kept]
            class Instantiated4
            {
                [Kept]
                public Instantiated4() { }
            }

            class NeverInstantiated5
            {
                public void Method() { }
            }

            class NeverInstantiated6
            {
            }

            static class Guarded6
            {
                public static void Run() { }

                public static void Cleanup() { }
            }

            class NeverInstantiated7
            {
            }

            static class Guarded7
            {
                public static void Run() { }
            }

            class NeverInstantiated8
            {
            }

            static class Guarded8
            {
                public static void Run() { }
            }

            struct NeverInstantiatedStruct
            {
            }

            static class Guarded9
            {
                public static void Run() { }
            }

            [Kept]
            class InstantiatedInSameMethodType
            {
                [Kept]
                public InstantiatedInSameMethodType() { }
            }

            [Kept]
            static class KeptGuarded10
            {
                [Kept]
                public static void Run() { }
            }

            [Kept]
            class InstantiatedLaterType
            {
                [Kept]
                public InstantiatedLaterType() { }
            }

            [Kept]
            static class KeptGuarded11
            {
                [Kept]
                public static void Run() { }
            }

            [Kept]
            static class KeptGuarded12
            {
                [Kept]
                public static void Run() { }
            }

            class NeverInstantiated12
            {
            }

            [Kept]
            class NonGuardingType
            {
                [Kept]
                public NonGuardingType() { }
            }

            static class Guarded12
            {
                public static void Run() { }
            }
        }
    }
}
