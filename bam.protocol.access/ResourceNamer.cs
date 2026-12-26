using System.Reflection;

namespace Bam.Protocol.Access;

/// <summary>
/// Names the <see cref="ResourceName"/> a call needs access to (bam.protocol#242, design Q2), from code the host
/// declares and never from what a caller sends: a service operation, an endpoint's route template or a menu command.
/// <list type="bullet">
/// <item><see cref="ForOperation(MethodInfo)"/>: <c>bam://&lt;product&gt;/service/&lt;Type&gt;/&lt;Method&gt;</c> for the
/// method that will actually run, named by the type that declares it. Access checks use this form.</item>
/// <item><see cref="ForOperation(Type, string)"/>: the same name from a declaring type and a method name.</item>
/// <item><see cref="ForOperationIdentifier"/>: the name an operation identifier's text spells, for display and logs;
/// never for authorizing what a caller sent.</item>
/// <item><see cref="ForRoute"/>: <c>bam://&lt;product&gt;/</c> and the template's literal segments up to the first
/// parameter, so <c>/admin/agents/{id}</c> is <c>bam://&lt;product&gt;/admin/agents</c>.</item>
/// <item><see cref="ForCommand"/>: <c>bam://&lt;product&gt;/command/&lt;menu&gt;/&lt;command&gt;</c>.</item>
/// </list>
/// Each method returns <see langword="null"/>, and never throws, when the parts don't make a name
/// <see cref="ResourceName"/> accepts; the caller denies on <see langword="null"/>. One instance serves the host, so
/// register it as a singleton.
/// </summary>
public sealed class ResourceNamer
{
    /// <summary>The segment under the product that service operations sit in.</summary>
    public const string ServiceSegment = "service";

    /// <summary>The segment under the product that menu commands sit in.</summary>
    public const string CommandSegment = "command";

    /// <summary>Creates a namer for one product.</summary>
    /// <param name="product">The product every name starts with, such as <c>bambot</c>: lowercase <c>a-z</c>, <c>0-9</c>, <c>.</c> and <c>-</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="product"/> isn't a product <see cref="ResourceName"/> accepts.</exception>
    public ResourceNamer(string product)
    {
        if (product is null || product.Contains('/') || !ResourceName.TryParse(ResourceName.Prefix + product, out ResourceName? name) || name!.IsAll)
        {
            throw new ArgumentException($"'{product}' isn't a product: lowercase a-z, 0-9, '.' and '-', starting with a letter or digit.", nameof(product));
        }
        Product = name;
    }

    /// <summary>The product's own name, <c>bam://&lt;product&gt;</c>.</summary>
    public ResourceName Product { get; }

    /// <summary>
    /// Names the service operation a resolved method is: <c>bam://&lt;product&gt;/service/&lt;Type&gt;/&lt;Method&gt;</c>,
    /// where <c>Type</c> is the simple name of the type that declares the method. This is the form an access check
    /// uses: resolve the caller's request to the method that will run, against the registered types, then name and
    /// authorize that method and dispatch the same one. An inherited method is named by the type that declares it.
    /// For a virtual or interface method, that is the declaration, not the override that runs: <c>B.V</c> resolved
    /// on a <c>D</c> runs <c>D.V</c> but is named <c>service/B/V</c>, so a grant on <c>service/B</c> covers every
    /// override registered behind <c>B</c>. Resolve to the most derived <see cref="MethodInfo"/> (for example
    /// through <c>D</c>'s own type) when an override must be authorized separately.
    /// </summary>
    /// <param name="method">The method that will run.</param>
    /// <returns>The name, or <see langword="null"/> when the method has no declaring type, has open generic parameters, or its type or name isn't a segment.</returns>
    public ResourceName? ForOperation(MethodInfo? method)
    {
        return method is null || method.ContainsGenericParameters ? null : ForOperation(method.DeclaringType, method.Name);
    }

    /// <summary>
    /// Names a service operation from the type that declares it and the method's name:
    /// <c>bam://&lt;product&gt;/service/&lt;Type&gt;/&lt;Method&gt;</c>, with the type's simple name. Prefer
    /// <see cref="ForOperation(MethodInfo)"/> on the resolved method; passing a type the method is only inherited
    /// into names a resource the call doesn't run.
    /// </summary>
    /// <param name="type">The type that declares the method.</param>
    /// <param name="method">The method's name.</param>
    /// <returns>
    /// The name, or <see langword="null"/> for a generic type, a type nested in a generic type (its simple name carries
    /// no type arguments, so every construction would share it), a generic parameter, or a name that isn't a segment.
    /// </returns>
    public ResourceName? ForOperation(Type? type, string? method)
    {
        return type is null || type.IsGenericType || type.IsGenericParameter || type.ContainsGenericParameters ? null : Name(ServiceSegment, type.Name, method);
    }

    /// <summary>
    /// The name an operation identifier's text spells, <c>{Type.FullName}+{Method}, {Assembly}[, ...]</c>: the type's
    /// simple name is what follows the last <c>.</c> or <c>+</c> of its full name, and the namespace and assembly are
    /// dropped. For an identifier <c>OperationIdentifier.For</c> wrote, this matches
    /// <see cref="ForOperation(MethodInfo)"/>. <b>Not for authorizing a caller's identifier:</b> the text names a type
    /// by its simple name, so a same-named type in another namespace or assembly, or a derived type the method is
    /// only inherited into, spells the same or a different name than the method that would run. Use it for display,
    /// logs and listing resources; authorize with <see cref="ForOperation(MethodInfo)"/> on the resolved method.
    /// </summary>
    /// <param name="operationIdentifier">The identifier.</param>
    /// <returns>The name, or <see langword="null"/> when the identifier doesn't parse, names a generic type, or its parts aren't segments.</returns>
    public ResourceName? ForOperationIdentifier(string? operationIdentifier)
    {
        if (!OperationIdentifier.TryParse(operationIdentifier, out string typeName, out string methodName, out string _)
            || typeName.IndexOfAny(TypeNameStops) >= 0)
        {
            return null;
        }
        string simpleName = typeName.Substring(typeName.LastIndexOfAny(TypeNameSeparators) + 1);
        return Name(ServiceSegment, simpleName, methodName);
    }

    /// <summary>
    /// Names an endpoint from its route template: the literal segments up to the first one holding a parameter.
    /// Parameters, optional and catch-all parameters, constraints and complex segments such as <c>{a}.{b}</c> or
    /// <c>file{n}</c> all end the name, and so does an escaped brace; a template with no literal segment first names
    /// the product. Stopping early only ever names a resource higher in the tree, which needs a grant at least as
    /// broad. Pass the matched endpoint's full template, group prefixes included, as its <c>RoutePattern.RawText</c>,
    /// never the request's path: a path is the caller's text and could name a resource the endpoint isn't. A pattern
    /// built from <c>RoutePattern</c> objects rather than a string has a <c>RawText</c> that leaves out a group prefix
    /// (and may be null); a null template has no name and is denied, and a template missing its prefix names a
    /// different resource, so build such patterns from strings or name them another way.
    /// </summary>
    /// <param name="routeTemplate">The route template, such as <c>/admin/agents/{id}</c>.</param>
    /// <returns>The name, or <see langword="null"/> when a literal segment isn't a segment <see cref="ResourceName"/> accepts, a segment is empty (<c>//</c>), or there are more than <see cref="ResourceName.MaximumSegments"/>.</returns>
    public ResourceName? ForRoute(string? routeTemplate)
    {
        if (routeTemplate is null || routeTemplate.Contains("//", StringComparison.Ordinal))
        {
            return null;
        }
        string template = routeTemplate.StartsWith("~/", StringComparison.Ordinal) ? routeTemplate.Substring(1) : routeTemplate;
        if (template.StartsWith('/'))
        {
            template = template.Substring(1);
        }
        if (template.EndsWith('/'))
        {
            template = template.Substring(0, template.Length - 1);
        }
        if (template.Length == 0)
        {
            return Product;
        }
        List<string> literals = new List<string>();
        foreach (string segment in template.Split('/'))
        {
            if (segment.Contains('{') || segment.Contains('}'))
            {
                break;
            }
            literals.Add(segment);
        }
        return Name(literals.ToArray());
    }

    /// <summary>Names a menu command: <c>bam://&lt;product&gt;/command/&lt;menu&gt;/&lt;command&gt;</c>.</summary>
    /// <param name="menu">The menu's name.</param>
    /// <param name="command">The command's name.</param>
    /// <returns>The name, or <see langword="null"/> when either isn't a segment.</returns>
    public ResourceName? ForCommand(string? menu, string? command)
    {
        return Name(CommandSegment, menu, command);
    }

    private static readonly char[] TypeNameSeparators = { '.', '+' };

    // An assembly-qualified generic argument list, an array or pointer suffix, or spaces: none of these is a simple
    // name, and a '.' inside brackets would otherwise pick the wrong part.
    private static readonly char[] TypeNameStops = { '[', ']', ',', '*', '&', ' ', '`' };

    private ResourceName? Name(params string?[] segments)
    {
        if (segments.Length == 0)
        {
            return Product;
        }
        foreach (string? segment in segments)
        {
            // A segment holding '/' would read as two and name a resource deeper than the one meant.
            if (string.IsNullOrEmpty(segment) || segment.Contains('/'))
            {
                return null;
            }
        }
        string text = Product.Value + "/" + string.Join("/", segments);
        return ResourceName.TryParse(text, out ResourceName? name) ? name : null;
    }
}
