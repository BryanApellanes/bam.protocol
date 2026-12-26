namespace Bam.Protocol.Access;

/// <summary>
/// Names the <see cref="ResourceName"/> a call needs access to (bam.protocol#242, design Q2), from code the host
/// declares and never from what a caller sends: a service operation, an endpoint's route template or a menu command.
/// <list type="bullet">
/// <item><see cref="ForOperation(Type, string)"/>: <c>bam://&lt;product&gt;/service/&lt;Type&gt;/&lt;Method&gt;</c>.</item>
/// <item><see cref="ForOperationIdentifier"/>: the same name from an <c>/invoke</c> operation identifier, so the
/// native server and the ASP.NET bridge name one method alike.</item>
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
    /// Names a service operation: <c>bam://&lt;product&gt;/service/&lt;Type&gt;/&lt;Method&gt;</c>, with the type's
    /// simple name. Pass the type that declares the method, as <c>OperationIdentifier.For</c> does, so this agrees with
    /// <see cref="ForOperationIdentifier"/>.
    /// </summary>
    /// <param name="type">The type that declares the method.</param>
    /// <param name="method">The method's name.</param>
    /// <returns>The name, or <see langword="null"/> when the type's simple name or the method isn't a segment (a generic type's <c>`1</c>, for one).</returns>
    public ResourceName? ForOperation(Type? type, string? method)
    {
        return type is null ? null : Name(ServiceSegment, type.Name, method);
    }

    /// <summary>
    /// Names the operation an <c>/invoke</c> operation identifier points at,
    /// <c>{Type.FullName}+{Method}, {Assembly}[, ...]</c>, the same way <see cref="ForOperation(Type, string)"/> names
    /// it: the type's simple name is what follows the last <c>.</c> or <c>+</c> of its full name. Name the target only
    /// after it resolves to a registered method: the identifier comes from the caller.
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
    /// broad. Pass the endpoint's template (a <c>RoutePattern.RawText</c> or the string given to <c>Map</c>), never
    /// the request's path: a path is the caller's text and could name a resource the endpoint isn't.
    /// </summary>
    /// <param name="routeTemplate">The route template, such as <c>/admin/agents/{id}</c>.</param>
    /// <returns>The name, or <see langword="null"/> when a literal segment isn't a segment <see cref="ResourceName"/> accepts, a segment is empty, or there are more than <see cref="ResourceName.MaximumSegments"/>.</returns>
    public ResourceName? ForRoute(string? routeTemplate)
    {
        if (routeTemplate is null)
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
