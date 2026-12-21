namespace Bam.Protocol.Server;

/// <summary>
/// Abstract base class for creating BAM responses based on authorization and initialization status.
/// </summary>
public abstract class BamResponseProvider : IBamResponseProvider
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BamResponseProvider"/> class.
    /// </summary>
    /// <param name="authorizationCalculator">The authorization calculator used for access decisions.</param>
    public BamResponseProvider(IAuthorizationCalculator authorizationCalculator)
    {
        this.AuthorizationCalculator = authorizationCalculator;
        this.InitializationStatusResponseHandlers =
            new Dictionary<InitializationStatus, Func<IBamResponse>>();
    }
    
    private  IAuthorizationCalculator AuthorizationCalculator { get; set; }

    protected Dictionary<InitializationStatus, Func<IBamResponse>> InitializationStatusResponseHandlers
    {
        get;
        set;
    }

    protected abstract IBamResponse CreateFailureResponse(BamServerInitializationContext initialization);
    
    /// <summary>
    /// Creates a response for the specified initialization context, delegating to status-specific handlers.
    /// </summary>
    /// <param name="initialization">The initialization context containing the current status.</param>
    /// <returns>The created response.</returns>
    public IBamResponse CreateResponse(BamServerInitializationContext initialization)
    {
        if (InitializationStatusResponseHandlers.ContainsKey(initialization.Status))
        {
            return InitializationStatusResponseHandlers[initialization.Status]();
        }

        return CreateFailureResponse(initialization);
    }


    /// <summary>
    /// Creates the response for a successfully initialized request from its authorization access level. The
    /// initialization travels with the call, never through provider state: one provider answers every request a
    /// server handles, concurrently (bam.protocol#227).
    /// </summary>
    /// <param name="initialization">The request's initialization context; its server context carries the access level.</param>
    /// <returns>The created response.</returns>
    protected IBamResponse CreateAccessResponse(BamServerInitializationContext initialization)
    {
        switch (initialization.ServerContext.AuthorizationCalculation.Access)
        {
            case BamAccess.Read:
                return CreateReadResponse(initialization);
            case BamAccess.Execute:
                return CreateExecuteResponse(initialization);
            case BamAccess.Write:
                return CreateWriteResponse(initialization);
            default:
            case BamAccess.Denied:
                LogAccessDenied(initialization.ServerContext);
                return CreateDeniedResponse(initialization);
        }
    }

    /// <summary>
    /// Creates a response for a denied access request.
    /// </summary>
    /// <param name="initialization">The initialization context of the denied request.</param>
    /// <returns>The denied response.</returns>
    public abstract IBamResponse CreateDeniedResponse(BamServerInitializationContext initialization);

    /// <summary>
    /// Creates a response for a read access request.
    /// </summary>
    /// <param name="initialization">The initialization context of the read request.</param>
    /// <returns>The read response.</returns>
    public abstract IBamResponse CreateReadResponse(BamServerInitializationContext initialization);

    /// <summary>
    /// Creates a response for an execute access request.
    /// </summary>
    /// <param name="initialization">The initialization context of the execute request.</param>
    /// <returns>The execute response.</returns>
    public abstract IBamResponse CreateExecuteResponse(BamServerInitializationContext initialization);

    /// <summary>
    /// Creates a response for a write access request.
    /// </summary>
    /// <param name="initialization">The initialization context of the write request.</param>
    /// <returns>The write response.</returns>
    public abstract IBamResponse CreateWriteResponse(BamServerInitializationContext initialization);

    /// <summary>
    /// Logs information when access is denied for a request.
    /// </summary>
    /// <param name="serverContext">The server context for the denied request.</param>
    public abstract void LogAccessDenied(IBamServerContext serverContext);
}