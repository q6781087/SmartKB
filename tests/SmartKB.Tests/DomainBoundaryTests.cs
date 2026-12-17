using System.Reflection;
using SmartKB.Domain.Entities;
using SmartKB.Domain.Enums;

namespace SmartKB.Tests;

public class DomainBoundaryTests
{
    [Fact]
    public void 实体和枚举随契约程序集发布_仅依赖基础库()
    {
        var assembly = typeof(IStore).Assembly;
        Assert.Same(assembly, typeof(KnowledgeBase).Assembly);
        Assert.Same(assembly, typeof(PermissionLevel).Assembly);
        Assert.All(assembly.GetReferencedAssemblies(), reference =>
            Assert.StartsWith("System.", reference.Name));
    }

    [Fact]
    public void 领域类型的成员签名不依赖同程序集的端口和配置契约()
    {
        const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Instance |
                                   BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var type in typeof(IStore).Assembly.GetTypes().Where(IsDomain))
        {
            if (type.BaseType is { } parent) Check(parent);
            foreach (var contract in type.GetInterfaces()) Check(contract);
            foreach (var field in type.GetFields(flags)) Check(field.FieldType);
            // 属性的访问器也包含在方法列表中。
            foreach (var method in type.GetMethods(flags).Cast<MethodBase>().Concat(type.GetConstructors(flags)))
            {
                if (method is MethodInfo info) Check(info.ReturnType);
                foreach (var parameter in method.GetParameters()) Check(parameter.ParameterType);
            }
        }

        static bool IsDomain(Type type) =>
            type.Namespace?.StartsWith("SmartKB.Domain.", StringComparison.Ordinal) == true;

        static void Check(Type type)
        {
            if (type.IsGenericParameter) return;
            if (type.GetElementType() is { } element) Check(element);
            foreach (var argument in type.GetGenericArguments()) Check(argument);
            if (type.Assembly == typeof(IStore).Assembly)
                Assert.True(IsDomain(type), $"领域模型引用了契约类型 {type.FullName}");
        }
    }
}
