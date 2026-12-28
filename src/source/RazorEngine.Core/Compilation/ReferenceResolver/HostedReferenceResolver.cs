using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace RazorEngine.Compilation.ReferenceResolver
{
    internal sealed class HostedReferenceResolver : IReferenceResolver
    {
        private readonly Func<IEnumerable<Assembly>> getAssemblies;

        internal HostedReferenceResolver(Func<IEnumerable<Assembly>> getAssemblies)
        {
            if (getAssemblies == null)
                throw new ArgumentNullException("getAssemblies");
            this.getAssemblies = getAssemblies;
        }

        public IEnumerable<CompilerReference> GetReferences(TypeContext context = null, IEnumerable<CompilerReference> includeAssemblies = null)
        {
            var assemblies = getAssemblies().Concat(new[] { typeof(object).Assembly, typeof(Templating.TemplateBase).Assembly });
            if (context != null)
                assemblies = assemblies.Concat(TypeAssemblies(context.TemplateType)).Concat(TypeAssemblies(context.ModelType));
            return assemblies.Where(UseCurrentAssembliesReferenceResolver.IsValidAssembly)
                .GroupBy(assembly => assembly.GetName().Name, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(assembly => assembly.GetName().Version)
                    .ThenBy(assembly => assembly.FullName, StringComparer.Ordinal)
                    .ThenBy(assembly => assembly.Location, StringComparer.OrdinalIgnoreCase).First())
                .OrderBy(assembly => assembly.GetName().Name, StringComparer.OrdinalIgnoreCase)
                .Select(CompilerReference.From)
                .Concat(includeAssemblies ?? Enumerable.Empty<CompilerReference>());
        }

        private static IEnumerable<Assembly> TypeAssemblies(Type type)
        {
            if (type == null)
                yield break;
            yield return type.Assembly;
            if (type.IsGenericType)
                foreach (var argument in type.GetGenericArguments())
                    foreach (var assembly in TypeAssemblies(argument))
                        yield return assembly;
        }
    }
}
