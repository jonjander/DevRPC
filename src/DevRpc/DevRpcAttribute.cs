using System;
using System.Diagnostics;

namespace DevRpc
{
    /// <summary>
    /// Exposes a member to DevRpc so an agent can reach it through the CC server.
    /// <list type="bullet">
    /// <item><b>Method</b>: can be invoked remotely; calls can be traced (arguments, result, exceptions, duration).</item>
    /// <item><b>Property / field</b>: can be read, written and watched for changes.</item>
    /// <item><b>Event</b>: can be listened to (each raise is logged with its arguments).</item>
    /// <item><b>Class / struct</b>: exposes every public method, property, field and event declared on it.</item>
    /// </list>
    /// The attribute is conditional on the DEVRPC symbol, which the DevRpc package defines while
    /// <c>&lt;DevRpcEnabled&gt;</c> is true. With <c>&lt;DevRpcEnabled&gt;false&lt;/DevRpcEnabled&gt;</c> the attributes,
    /// the weaving and every <see cref="DevRpcLog"/>/<see cref="DevRpcAgent"/> call are compiled out.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Event,
        AllowMultiple = false, Inherited = false)]
    [Conditional("DEVRPC")]
    public sealed class DevRpcAttribute : Attribute
    {
        public DevRpcAttribute() { }

        /// <param name="description">Shown to the agent in the catalog. Say what the member does and when to use it.</param>
        public DevRpcAttribute(string description) { Description = description; }

        /// <summary>Shown to the agent in the catalog.</summary>
        public string? Description { get; set; }

        /// <summary>Alternative name used in the catalog instead of the member name.</summary>
        public string? Name { get; set; }

        /// <summary>
        /// Start listening immediately: trace calls (methods), log raises (events) or log changes (properties/fields)
        /// from process start, without the agent having to turn it on.
        /// </summary>
        public bool Trace { get; set; }

        /// <summary>Properties/fields: the agent may read but not write the value.</summary>
        public bool ReadOnly { get; set; }

        /// <summary>Excludes this member when its class is marked with [DevRpc].</summary>
        public bool Ignore { get; set; }
    }
}
