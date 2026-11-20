using System.Text.Json;
using DockerDiagram.Models;

namespace DockerDiagram.ApplicationServices
{
    /// <summary>
    /// Docker에 아직 반영하지 않은 Swarm service 전체 설계안을 노드에 보존합니다.
    /// 디스크에 기록할 때는 FileService가 반환 문자열 전체를 보호합니다.
    /// </summary>
    public static class SwarmServiceDesignSerializer
    {
        private static readonly JsonSerializerOptions Options = new();

        public static string Serialize(SwarmServiceCreateOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();
            return JsonSerializer.Serialize(options, Options);
        }

        public static SwarmServiceCreateOptions? Deserialize(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                SwarmServiceCreateOptions? options = JsonSerializer.Deserialize<SwarmServiceCreateOptions>(json, Options);
                options?.Validate();
                return options;
            }
            catch (JsonException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }
}
