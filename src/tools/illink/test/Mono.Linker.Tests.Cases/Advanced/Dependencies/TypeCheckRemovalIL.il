.assembly extern mscorlib
{
}
.assembly 'library'
{
  .hash algorithm 0x00008004
  .ver  0:0:0:0
}
.module library.dll

.namespace Mono.Linker.Tests.Cases.Advanced.Dependencies
{
  .class public auto ansi beforefieldinit NeverInstantiated
    extends [mscorlib]System.Object
  {
  }

  .class public auto ansi abstract sealed beforefieldinit KeptGuarded
    extends [mscorlib]System.Object
  {
    .method public static hidebysig void Run() cil managed
    {
      ret
    }
  }

  .class public auto ansi abstract sealed beforefieldinit TypeCheckRemovalIL
    extends [mscorlib]System.Object
  {
    // o > (null as NeverInstantiated), which is true for any object
    .method public static hidebysig void CgtUnWithFailingTypeCheckAsRightOperand(object o) cil managed
    {
      ldarg.0
      ldnull
      isinst Mono.Linker.Tests.Cases.Advanced.Dependencies.NeverInstantiated
      cgt.un
      brfalse.s END
      call void Mono.Linker.Tests.Cases.Advanced.Dependencies.KeptGuarded::Run()
    END:
      ret
    }
  }
}
