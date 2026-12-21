using System.Reflection;

namespace Bam.Protocol;

/// <summary>
/// Identifies a specific operation (method) that can be invoked remotely, using the format "TypeFullName+MethodName, AssemblyFullName".
/// </summary>
public class OperationIdentifier : IOperationIdentifier
{
    /// <inheritdoc />
    public string Value { get; } = null!;

    /// <summary>
    /// Creates an operation identifier string for the specified method on type <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The type containing the method.</typeparam>
    /// <param name="methodName">The name of the method.</param>
    /// <returns>The operation identifier string.</returns>
    public static string For<T>(string methodName)
    {
        return For(typeof(T), methodName);
    }

    /// <summary>
    /// Creates an operation identifier string for the specified method on the given type.
    /// </summary>
    /// <param name="type">The type containing the method.</param>
    /// <param name="methodName">The name of the method.</param>
    /// <returns>The operation identifier string.</returns>
    /// <exception cref="OperationResolutionException">
    /// Thrown when <paramref name="type"/> has no public method named <paramref name="methodName"/>, or more than
    /// one (an identifier names a method by name alone, so an overload can't be told apart), or when the method is
    /// inherited and the name is ambiguous on the type that declares it, where the identifier would point.
    /// </exception>
    public static string For(Type type, string methodName)
    {
        Args.ThrowIfNull(type, "type");
        return For(ResolveMethod(type, methodName));
    }

    /// <summary>
    /// Finds the method <paramref name="methodName"/> names on <paramref name="type"/> such that the identifier
    /// <see cref="For(MethodInfo)"/> writes for it resolves back to it.
    /// </summary>
    /// <remarks>
    /// The identifier names the method's declaring type, so an inherited method is checked again there: a name that
    /// is unique on a derived type can be overloaded on the base (a static overload isn't inherited by
    /// <see cref="Type.GetMethod(string, BindingFlags)"/> without <see cref="BindingFlags.FlattenHierarchy"/>).
    /// </remarks>
    /// <exception cref="OperationResolutionException">Thrown when the name is missing or ambiguous on either type.</exception>
    internal static MethodInfo ResolveMethod(Type type, string methodName)
    {
        Args.ThrowIfNull(type, nameof(type));
        Args.ThrowIfNull(methodName, nameof(methodName));
        MethodInfo method = FindMethod(type, methodName);
        Type? declaringType = method.DeclaringType;
        if (declaringType is not null && declaringType != type)
        {
            _ = FindMethod(declaringType, methodName);
        }

        return method;
    }

    /// <summary>
    /// Creates an operation identifier string for the specified method info.
    /// </summary>
    /// <param name="method">The method info.</param>
    /// <returns>The operation identifier string in the format "TypeFullName+MethodName, AssemblyFullName".</returns>
    public static string For(MethodInfo method)
    {
        Args.ThrowIfNull(method, nameof(method));
        return $"{method.DeclaringType!.FullName}+{method.Name}, {method.DeclaringType.Assembly.FullName}";
    }

    /// <summary>
    /// Resolves a <see cref="MethodInfo"/> from an operation identifier string.
    /// </summary>
    /// <param name="operationIdentifier">The operation identifier string.</param>
    /// <returns>The resolved <see cref="MethodInfo"/>.</returns>
    /// <remarks>
    /// Parsed the way <see cref="TryParse"/> describes, so a nested type resolves. The assembly is loaded by its
    /// simple name, ignoring version, culture and token.
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown when <paramref name="operationIdentifier"/> isn't in the identifier format.</exception>
    /// <exception cref="System.IO.FileNotFoundException">Thrown when no assembly with that simple name can be loaded.</exception>
    /// <exception cref="OperationResolutionException">
    /// Thrown when the assembly has no such type, or the type has no public method of that name or more than one.
    /// </exception>
    public static MethodInfo ToMethod(string operationIdentifier)
    {
        Args.ThrowIfNull(operationIdentifier, nameof(operationIdentifier));
        if (!TryParse(operationIdentifier, out string typeName, out string methodName, out string assemblyName))
        {
            throw new ArgumentException($"'{Quoted(operationIdentifier)}' is not an operation identifier (TypeFullName+MethodName, AssemblyName).", nameof(operationIdentifier));
        }

        Assembly assembly = Assembly.Load(assemblyName);
        Type? type = assembly.GetType(typeName);
        if (type is null)
        {
            throw new OperationResolutionException(Quoted(typeName), Quoted(methodName), 0,
                $"The assembly '{Quoted(assemblyName)}' has no type '{Quoted(typeName)}'.");
        }

        return FindMethod(type, methodName);
    }

    /// <summary>
    /// Splits an operation identifier into its type full name, method name and assembly simple name.
    /// </summary>
    /// <remarks>
    /// The format is the one <see cref="For(MethodInfo)"/> writes:
    /// <c>{Type.FullName}+{Method}, {AssemblyName}[, Version=..., Culture=..., PublicKeyToken=...]</c>. The last
    /// <c>+</c> before the first comma separates type from method, so nested types (whose full names contain
    /// <c>+</c>) parse too. Only the assembly's simple name is kept. A closed generic type isn't supported: its full
    /// name contains commas, so it either fails to parse or splits in the wrong place.
    /// </remarks>
    /// <param name="operationIdentifier">The operation identifier string.</param>
    /// <param name="typeName">The type's full name, or empty when parsing fails.</param>
    /// <param name="methodName">The method name, or empty when parsing fails.</param>
    /// <param name="assemblyName">The assembly's simple name, or empty when parsing fails.</param>
    /// <returns><see langword="true"/> when all three parts are present.</returns>
    public static bool TryParse(string? operationIdentifier, out string typeName, out string methodName, out string assemblyName)
    {
        typeName = string.Empty;
        methodName = string.Empty;
        assemblyName = string.Empty;
        if (string.IsNullOrWhiteSpace(operationIdentifier))
        {
            return false;
        }

        int firstComma = operationIdentifier.IndexOf(',');
        if (firstComma <= 0)
        {
            return false;
        }

        string typeAndMethod = operationIdentifier.Substring(0, firstComma);
        int methodSeparator = typeAndMethod.LastIndexOf('+');
        if (methodSeparator <= 0 || methodSeparator == typeAndMethod.Length - 1)
        {
            return false;
        }

        string[] assemblyParts = operationIdentifier.Substring(firstComma + 1).Split(',');
        string simpleName = assemblyParts[0].Trim();
        if (simpleName.Length == 0)
        {
            return false;
        }

        typeName = typeAndMethod.Substring(0, methodSeparator).Trim();
        methodName = typeAndMethod.Substring(methodSeparator + 1).Trim();
        assemblyName = simpleName;
        return typeName.Length > 0 && methodName.Length > 0;
    }

    /// <summary>
    /// Finds the public instance or static method named <paramref name="methodName"/> on <paramref name="type"/>,
    /// deciding ambiguity the way the <c>/invoke</c> host does: <see cref="Type.GetMethod(string, BindingFlags)"/>.
    /// The host's other refusals (special-name accessors, open generic methods, inherited members) aren't applied here.
    /// </summary>
    /// <remarks>
    /// Same-name methods are ambiguous only when their signatures differ. A <c>new</c> method that hides a base
    /// method with the same signature resolves to the most derived one, so it is not refused.
    /// </remarks>
    private static MethodInfo FindMethod(Type type, string methodName)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
        MethodInfo? method;
        try
        {
            method = type.GetMethod(methodName, flags);
        }
        catch (AmbiguousMatchException)
        {
            int signatures = type.GetMethods(flags)
                .Where(candidate => string.Equals(candidate.Name, methodName, StringComparison.Ordinal))
                .Select(SignatureOf)
                .Distinct(StringComparer.Ordinal)
                .Count();
            throw new OperationResolutionException(type.FullName ?? type.Name, Quoted(methodName), signatures,
                $"'{type.FullName}.{Quoted(methodName)}' has {signatures} overloads. An operation identifier names a method by name alone, so it can't choose one; give each overload its own name.");
        }

        if (method is null)
        {
            throw new OperationResolutionException(type.FullName ?? type.Name, Quoted(methodName), 0,
                $"'{type.FullName}' has no public method named '{Quoted(methodName)}'.");
        }

        return method;
    }

    private const int MaxQuotedLength = 200;

    private static string Quoted(string text)
    {
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length <= MaxQuotedLength ? singleLine : singleLine.Substring(0, MaxQuotedLength) + "...";
    }

    private static string SignatureOf(MethodInfo method)
    {
        string parameters = string.Join(",", method.GetParameters().Select(parameter => parameter.ParameterType.ToString()));
        return $"{(method.IsGenericMethodDefinition ? method.GetGenericArguments().Length : 0)}({parameters})";
    }
}