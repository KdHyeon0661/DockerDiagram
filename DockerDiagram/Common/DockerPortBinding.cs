using System;
using System.Net;

namespace DockerDiagram.Common
{
    internal readonly record struct DockerPortBinding(IPAddress? Address, int Port, string Protocol)
    {
        internal static DockerPortBinding? GetFixedHostBinding(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            try
            {
                Parse(value, out string hostIp, out string hostPort, out string containerPort);
                if (!int.TryParse(hostPort, out int port) || port is < 1 or > 65535)
                    return null;

                IPAddress? address = null;
                if (hostIp.Length != 0 && !IPAddress.TryParse(hostIp, out address))
                    return null;
                if (address?.IsIPv4MappedToIPv6 == true)
                    address = address.MapToIPv4();

                int separator = containerPort.IndexOf('/');
                string protocol = separator < 0 ? "tcp" : containerPort[(separator + 1)..];
                return new DockerPortBinding(address, port, protocol);
            }
            catch (FormatException)
            {
                return null;
            }
        }

        internal bool ConflictsWith(DockerPortBinding other)
        {
            if (Port != other.Port || !string.Equals(Protocol, other.Protocol, StringComparison.OrdinalIgnoreCase))
                return false;
            if (Equals(Address, other.Address))
                return true;

            // The daemon or bridge driver can change the implicit bind address.
            return Address != null && other.Address != null &&
                   Address.AddressFamily == other.Address.AddressFamily &&
                   (IsWildcard(Address) || IsWildcard(other.Address));
        }

        private static bool IsWildcard(IPAddress address) =>
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

        internal static void Parse(string value, out string hostIp, out string hostPort, out string containerPort)
        {
            string input = value.Trim();
            hostIp = string.Empty;
            hostPort = "0";

            if (input.StartsWith('['))
            {
                int closingBracket = input.IndexOf(']');
                if (closingBracket <= 1 || closingBracket + 1 >= input.Length || input[closingBracket + 1] != ':')
                    throw new FormatException($"포트 바인딩의 IPv6 형식이 올바르지 않습니다: {value}");

                hostIp = input[1..closingBracket];
                input = input[(closingBracket + 2)..];
            }

            string[] parts = input.Split(':');
            if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[^2]))
                hostPort = parts[^2].Trim();
            if (parts.Length > 2 && hostIp.Length == 0)
                hostIp = string.Join(":", parts[..^2]).Trim();

            containerPort = parts[^1].Trim();
            if (containerPort.Length == 0)
                throw new FormatException($"컨테이너 포트가 비어 있습니다: {value}");
        }
    }
}
