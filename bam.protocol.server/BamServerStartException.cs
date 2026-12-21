namespace Bam.Protocol.Server
{
    /// <summary>
    /// Thrown by <see cref="BamServer.Start"/>, and faults <see cref="BamServer.StartAsync"/>, when a listener didn't bind,
    /// so the server didn't start (bam.protocol#205).
    /// </summary>
    public class BamServerStartException : InvalidOperationException
    {
        /// <summary>
        /// Initializes a new instance of <see cref="BamServerStartException"/>.
        /// </summary>
        /// <param name="serverName">The name of the server that didn't start.</param>
        /// <param name="what">What failed, for example <c>couldn't bind TCP 0.0.0.0:8413</c>.</param>
        /// <param name="innerException">The exception that failed it.</param>
        public BamServerStartException(string? serverName, string what, Exception innerException)
            : base($"The server {serverName} didn't start: {what}: {innerException.Message}", innerException)
        {
            ServerName = serverName;
        }

        /// <summary>
        /// Gets the name of the server that didn't start.
        /// </summary>
        public string? ServerName { get; }
    }
}
