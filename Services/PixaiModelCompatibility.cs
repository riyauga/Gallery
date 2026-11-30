using System.Text;

namespace Gallery.Services;

/// <summary>仅规范化已验证原版 PixAI 导出中的 Reshape 属性；不修改权重或磁盘文件。</summary>
internal static class PixaiModelCompatibility
{
    internal const string OriginalHash = "b92931bb37dc464697be6e79c963d4cb456dc260936e936a040b0a79845df31c";

    internal static byte[] LoadForDirectML(string path)
    {
        var model = File.ReadAllBytes(path);
        var graph = Fields(model, 0, model.Length).Single(field => field.Number == 7);
        var changed = 0;
        foreach (var node in Fields(model, graph.Start, graph.End).Where(field => field.Number == 1))
        {
            var fields = Fields(model, node.Start, node.End).ToArray();
            if (!fields.Any(field => field.Number == 4 && Text(model, field) == "Reshape")) continue;
            foreach (var attribute in fields.Where(field => field.Number == 5))
            {
                var parts = Fields(model, attribute.Start, attribute.End).ToArray();
                if (!parts.Any(field => field.Number == 1 && Text(model, field) == "allowzero")) continue;
                var value = parts.Single(field => field.Number == 3);
                if (model[value.Start] != 1) continue;
                model[value.Start] = 0;
                changed++;
            }
        }
        AppService.DebugLog($"pixai DirectML compatibility: normalized {changed} Reshape attributes in memory");
        return model;
    }

    // 只遍历上述 SHA-256 已知模型的 protobuf 层级；未知模型不进入这条路径。
    private readonly record struct Field(int Number, int Start, int End);

    private static string Text(byte[] bytes, Field field)
        => Encoding.UTF8.GetString(bytes, field.Start, field.End - field.Start);

    private static IEnumerable<Field> Fields(byte[] bytes, int start, int end)
    {
        var position = start;
        while (position < end)
        {
            var key = ReadVarint(bytes, ref position);
            var valueStart = position;
            switch (key & 7)
            {
                case 0: ReadVarint(bytes, ref position); break;
                case 1: position += 8; break;
                case 2:
                    var length = checked((int)ReadVarint(bytes, ref position));
                    valueStart = position;
                    position += length;
                    break;
                case 5: position += 4; break;
                default: throw new InvalidDataException("PixAI 原版模型包含不支持的 protobuf 字段");
            }
            yield return new((int)(key >> 3), valueStart, position);
        }
    }

    private static ulong ReadVarint(byte[] bytes, ref int position)
    {
        ulong result = 0;
        var shift = 0;
        byte part;
        do
        {
            part = bytes[position++];
            result |= (ulong)(part & 127) << shift;
            shift += 7;
        } while ((part & 128) != 0);
        return result;
    }
}
