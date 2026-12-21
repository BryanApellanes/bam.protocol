using System.Reflection;
using Bam.DependencyInjection;
using Newtonsoft.Json;

namespace Bam.Protocol;

/// <summary>
/// Represents a request to invoke a specific method, including operation identifier, serialized context, and arguments.
/// </summary>
public class MethodInvocationRequest : IInvocationRequest
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MethodInvocationRequest"/> class for deserialization.
    /// </summary>
    public MethodInvocationRequest()
    {
        this.Arguments = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MethodInvocationRequest"/> class for the specified method.
    /// </summary>
    /// <param name="methodInfo">The method to invoke.</param>
    public MethodInvocationRequest(MethodInfo methodInfo): this(null!, methodInfo)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MethodInvocationRequest"/> class with the specified instance and operation identifier.
    /// </summary>
    /// <param name="instance">The object instance to invoke the method on.</param>
    /// <param name="operationIdentifier">The operation identifier string.</param>
    public MethodInvocationRequest(object instance, string operationIdentifier): this(instance, Protocol.OperationIdentifier.ToMethod(operationIdentifier))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MethodInvocationRequest"/> class with the specified instance and method info.
    /// </summary>
    /// <param name="instance">The object instance to invoke the method on.</param>
    /// <param name="methodInfo">The method to invoke.</param>
    public MethodInvocationRequest(object instance, MethodInfo methodInfo)
    {
        Args.ThrowIfNull(methodInfo, nameof(methodInfo));
        this.Instance = instance;
        this.MethodInfo = methodInfo;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MethodInvocationRequest"/> class with the specified instance, method name, and arguments.
    /// </summary>
    /// <param name="instance">The object instance to invoke the method on.</param>
    /// <param name="methodName">The name of the method to invoke.</param>
    /// <param name="arguments">The arguments to pass to the method.</param>
    public MethodInvocationRequest(object instance, string methodName, params object[] arguments)
    {
        Args.ThrowIfNull(instance);
        Args.ThrowIfNull(methodName, nameof(methodName));
        this.Instance = instance;
        this.MethodInfo = instance.GetType().GetMethod(methodName, arguments.Select(arg => arg.GetType()).ToArray())!;
        Args.ThrowIfNull(this.MethodInfo, nameof(this.MethodInfo));
    }
    
    /// <summary>
    /// Creates a <see cref="MethodInvocationRequest"/> for the specified instance, method name, and arguments.
    /// </summary>
    /// <param name="instance">The object instance to invoke the method on.</param>
    /// <param name="methodName">The name of the method to invoke.</param>
    /// <param name="arguments">The arguments to pass to the method.</param>
    /// <returns>A new <see cref="MethodInvocationRequest"/> instance.</returns>
    /// <exception cref="OperationResolutionException">Thrown when the method is missing or its name is overloaded.</exception>
    public static MethodInvocationRequest For(object instance, string methodName, params object[] arguments)
    {
        Args.ThrowIfNull(instance, nameof(instance));
        MethodInfo methodInfo = Protocol.OperationIdentifier.ResolveMethod(instance.GetType(), methodName);

        string operationIdentifier = Protocol.OperationIdentifier.For(methodInfo);
        return new MethodInvocationRequest(instance, operationIdentifier)
        {
            Arguments = Argument.ForValues(methodInfo, arguments)
        };
    }

    /// <summary>
    /// Creates a <see cref="MethodInvocationRequest"/> for a method on the specified type.
    /// </summary>
    /// <typeparam name="T">The type containing the method.</typeparam>
    /// <param name="methodName">The name of the method to invoke.</param>
    /// <param name="arguments">The arguments to pass to the method.</param>
    /// <returns>A new <see cref="MethodInvocationRequest"/> instance.</returns>
    public static MethodInvocationRequest For<T>(string methodName, params object[] arguments)
    {
        return For(typeof(T), methodName, arguments);
    }

    /// <summary>
    /// Creates a <see cref="MethodInvocationRequest"/> for a method on the specified type.
    /// </summary>
    /// <param name="type">The type containing the method.</param>
    /// <param name="methodName">The name of the method to invoke.</param>
    /// <param name="arguments">The arguments to pass to the method.</param>
    /// <returns>A new <see cref="MethodInvocationRequest"/> instance.</returns>
    /// <exception cref="OperationResolutionException">Thrown when the method is missing or its name is overloaded.</exception>
    public static MethodInvocationRequest For(Type type, string methodName, params object[] arguments)
    {
        return For(Protocol.OperationIdentifier.ResolveMethod(type, methodName), arguments);
    }

    /// <summary>
    /// Creates a <see cref="MethodInvocationRequest"/> for the specified method info and arguments.
    /// </summary>
    /// <param name="methodInfo">The method to invoke.</param>
    /// <param name="arguments">The arguments to pass to the method.</param>
    /// <returns>A new <see cref="MethodInvocationRequest"/> instance.</returns>
    public static MethodInvocationRequest For(MethodInfo methodInfo, params object[] arguments)
    {
        Args.ThrowIfNull(methodInfo, nameof(methodInfo));
        
        return new MethodInvocationRequest(methodInfo)
        {
            Arguments = Argument.ForValues(methodInfo, arguments)
        };
    }

    /// <summary>
    /// Initializes the invocation request for a client to transmit to a server: sets the
    /// <see cref="OperationIdentifier"/>, and, only when a registry is given, captures the instance
    /// context of a non-static method.
    /// </summary>
    /// <param name="instanceProvider">
    /// The registry used to resolve and serialize the instance of a non-static method. Leave it out
    /// for a call the server dispatches itself: the request then carries no instance context
    /// (<see cref="SerializedContext"/> stays null) and the server supplies the instance from its
    /// own registry (bam.protocol#65). This holds for a request built with an instance in hand
    /// (<c>new MethodInvocationRequest(instance, ...)</c>) too: without a registry that instance's state
    /// is not sent, and the server's instance runs the call.
    /// </param>
    public void ClientInitialize(ServiceRegistry? instanceProvider = null)
    {
        if (MethodInfo != null)
        {
            this.OperationIdentifier = Bam.Protocol.OperationIdentifier.For(MethodInfo);


            if (!MethodInfo.IsStatic && instanceProvider != null)
            {
                if (Instance == null)
                {
                    Type? type = MethodInfo.DeclaringType;
                    if (type != null)
                    {
                        Instance = instanceProvider.Get(type);
                    }
                }

                if (Instance != null)
                {
                    InvocationContextSerializer serializer = instanceProvider.Get<InvocationContextSerializer>();
                    ContextSerializationFormat = serializer.Format;
                    SerializedContext = serializer.Serialize(Instance);
                }
            }
        }
    }

    /// <summary>
    /// Initializes the invocation request for server-side execution, resolving the method and instance context.
    /// </summary>
    /// <param name="instanceProvider">The service registry to resolve instances from.</param>
    public void ServerInitialize(ServiceRegistry? instanceProvider = null)
    {
        if (MethodInfo == null)
        {
            SetMethodInfo(instanceProvider);
        }

        if (!MethodInfo!.IsStatic && Instance == null)
        {
            if (string.IsNullOrEmpty(SerializedContext))
            {
                Instance = instanceProvider!.Get(MethodInfo.DeclaringType!);
            }
            else
            {
                Instance = instanceProvider!.Get<InvocationContextSerializer>().Deserialize(MethodInfo.DeclaringType!, SerializedContext);
            }
        }
    }
    
    protected object Instance { get; set; } = null!;
    protected MethodInfo MethodInfo { get; set; } = null!;


    /// <inheritdoc />
    public string ContextSerializationFormat { get; private set; } = null!;

    /// <inheritdoc />
    public string OperationIdentifier { get; set; } = null!;

    /// <inheritdoc />
    public string SerializedContext { get; set; } = null!;

    /// <inheritdoc />
    public Dictionary<string, object?> Arguments { get; set; } = null!;

    /// <summary>
    /// Invokes the method and returns the result cast to the specified type.
    /// </summary>
    /// <typeparam name="T">The expected return type.</typeparam>
    /// <returns>The result of the method invocation.</returns>
    public T Invoke<T>()
    {
        return (T)Invoke();
    }

    /// <summary>
    /// Invokes the method with the stored arguments, matching by parameter name.
    /// </summary>
    /// <remarks>
    /// Each supplied argument is first coerced to its parameter's declared type by
    /// <see cref="InvocationArgumentCoercer"/>, because a deserialized <see cref="Arguments"/> dictionary holds
    /// untyped JSON representations (Newtonsoft <c>JObject</c>/<c>JValue</c>, System.Text.Json <c>JsonElement</c>)
    /// that reflection would otherwise refuse. A parameter with no supplied argument takes its declared default; one
    /// with no default is required, and its absence is reported by name.
    /// </remarks>
    /// <returns>The result of the method invocation.</returns>
    /// <exception cref="InvocationArgumentException">
    /// A supplied argument cannot be converted to its parameter type, or a parameter without a default was not supplied.
    /// </exception>
    public object Invoke()
    {
        ParameterInfo[] parameters = MethodInfo.GetParameters();
        object?[] values = new object?[parameters.Length];
        for (int i = 0; i < parameters.Length; i++)
        {
            string name = parameters[i].Name!;
            if (Arguments.TryGetValue(name, out object? value))
            {
                values[i] = InvocationArgumentCoercer.Coerce(name, value, parameters[i].ParameterType);
            }
            else if (parameters[i].HasDefaultValue)
            {
                values[i] = parameters[i].DefaultValue;
            }
            else
            {
                throw new InvocationArgumentException(name, parameters[i].ParameterType);
            }
        }

        return MethodInfo.Invoke(Instance, values)!;
    }
    
    /// <summary>
    /// Resolves the method and instance context before server-side invocation.
    /// </summary>
    /// <param name="instanceProvider">The optional service registry used to resolve instances and deserializers.</param>
    protected void SetMethodInfo(ServiceRegistry? instanceProvider = null)
    {
        MethodInfo = Bam.Protocol.OperationIdentifier.ToMethod(OperationIdentifier);
        if (!MethodInfo.IsStatic)
        {
            if (SerializedContext == null)
            {
                Instance = instanceProvider!.Get(MethodInfo.DeclaringType!);
            }
            else
            {
                InvocationContextSerializer serializer = instanceProvider!.Get<InvocationContextSerializer>();
                Instance = serializer.Deserialize(MethodInfo.DeclaringType!, SerializedContext);
            }
        }
    }
}