using System.Reflection;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;

namespace DayZPulse.Web;

/// <summary>
/// Описание HTTP API панели. Маршруты берутся из самого ASP.NET
/// (<see cref="EndpointDataSource"/>), а не из отдельного списка — поэтому
/// страница «API» никогда не расходится с фактическим кодом: добавили
/// эндпоинт — он сразу виден. Параметры (пути, запроса, тела) берутся из
/// сигнатуры обработчика и метаданных эндпоинта.
/// </summary>
public static class ApiDocsEndpoints
{
    /// <summary>Один параметр запроса для страницы «API».</summary>
    private sealed record ApiParam(string Name, string In, string Type, bool Required);

    /// <summary>Один маршрут API для страницы «API».</summary>
    private sealed record ApiRoute(
        string Method, string Path, bool Auth, string Category,
        IReadOnlyList<ApiParam> Params, IReadOnlyList<ApiParam> Body);

    /// <summary>Регистрирует <c>GET /api/api-docs</c> со списком маршрутов.</summary>
    public static void MapApiDocs(this WebApplication app)
    {
        app.MapGet("/api/api-docs", (IEnumerable<EndpointDataSource> sources) =>
        {
            var items = new List<ApiRoute>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var source in sources)
            {
                foreach (var endpoint in source.Endpoints)
                {
                    if (endpoint is not RouteEndpoint route)
                    {
                        continue;
                    }

                    var pattern = "/" + (route.RoutePattern.RawText ?? "").TrimStart('/');

                    // Только API: страницы и веб-сокеты не показываем.
                    if (!pattern.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var methods = route.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
                    var method = methods is { Count: > 0 } ? string.Join(", ", methods) : "GET";

                    if (!seen.Add(method + " " + pattern))
                    {
                        continue;
                    }

                    // Маршруты входа и первичной настройки доступны без входа.
                    var isOpen = pattern.StartsWith("/api/auth/", StringComparison.OrdinalIgnoreCase)
                                 || pattern.Equals("/api/setup", StringComparison.OrdinalIgnoreCase)
                                 || pattern.StartsWith("/api/setup/", StringComparison.OrdinalIgnoreCase);

                    var handler = route.Metadata.GetMetadata<MethodInfo>();
                    var (pars, body) = DescribeParameters(pattern, handler);

                    items.Add(new ApiRoute(method, pattern, !isOpen, CategoryOf(pattern), pars, body));
                }
            }

            var ordered = items
                .OrderBy(i => i.Category)
                .ThenBy(i => i.Path)
                .ToArray();

            return Results.Ok(new { count = ordered.Length, endpoints = ordered });
        });
    }

    /// <summary>
    /// Разбирает параметры обработчика: путь (из шаблона), строку запроса и тело.
    /// Тело — единственный сложный тип; простые типы (кроме служб и HttpContext)
    /// идут в строку запроса. Для тела раскрываем поля DTO — это и есть «ключи»,
    /// которые нужно передать.
    /// </summary>
    private static (List<ApiParam> Params, List<ApiParam> Body) DescribeParameters(string pattern, MethodInfo? handler)
    {
        var result = new List<ApiParam>();
        var body = new List<ApiParam>();
        var pathNames = ExtractPathNames(pattern);

        foreach (var (name, type) in pathNames)
        {
            result.Add(new ApiParam(name, "path", type, true));
        }

        if (handler is null)
        {
            return (result, body);
        }

        foreach (var parameter in handler.GetParameters())
        {
            var type = parameter.ParameterType;
            var name = parameter.Name ?? "arg";

            // Служебные: HttpContext, CancellationToken, внедряемые службы.
            if (type == typeof(HttpContext) || type == typeof(CancellationToken))
            {
                continue;
            }

            if (IsService(type))
            {
                continue;
            }

            if (pathNames.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // Сложный тип — тело запроса: показываем его поля («ключи»).
            if (IsComplex(type))
            {
                var nullability = new NullabilityInfoContext();

                foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (property.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    // Поле обязательно, если оно не допускает null. Value-тип без
                    // Nullable<> — обязателен; ссылочный — по аннотации NRT.
                    var propertyType = property.PropertyType;
                    bool required;
                    if (Nullable.GetUnderlyingType(propertyType) is not null)
                    {
                        required = false;
                    }
                    else if (propertyType.IsValueType)
                    {
                        required = true;
                    }
                    else
                    {
                        try
                        {
                            required = nullability.Create(property).ReadState == NullabilityState.NotNull;
                        }
                        catch
                        {
                            required = false;
                        }
                    }

                    body.Add(new ApiParam(ToCamel(property.Name), "body",
                        FriendlyType(propertyType), required));
                }

                continue;
            }

            // Простой тип — параметр строки запроса.
            result.Add(new ApiParam(name, "query", FriendlyType(type),
                !parameter.IsOptional && !parameter.HasDefaultValue && IsNullableRequired(type, parameter)));
        }

        return (result, body);
    }

    /// <summary>Имя свойства в camelCase, как в JSON-ответах панели.</summary>
    private static string ToCamel(string name) =>
        string.IsNullOrEmpty(name) || char.IsLower(name[0])
            ? name
            : char.ToLowerInvariant(name[0]) + name[1..];

    private static bool IsNullableRequired(Type type, ParameterInfo parameter)
    {
        // Ссылочные/Nullable — не обязательны; значимые без значения по умолчанию — обязательны.
        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying is not null)
        {
            return false;
        }

        if (!type.IsValueType)
        {
            return false;
        }

        return !parameter.IsOptional && !parameter.HasDefaultValue;
    }

    /// <summary>Тип — служба (интерфейс или из инфраструктуры панели), а не вход.</summary>
    private static bool IsService(Type type)
    {
        if (type.IsInterface)
        {
            return true;
        }

        var ns = type.Namespace ?? "";
        return ns.StartsWith("DayZPulse.", StringComparison.Ordinal)
               && type.Name is not ("ServerCreateRequest" or "NoteRequest" or "CommandRequest")
               && !type.Name.EndsWith("Request", StringComparison.Ordinal)
               && !type.Name.EndsWith("Update", StringComparison.Ordinal)
               && !type.Name.EndsWith("Patch", StringComparison.Ordinal)
               && !type.IsEnum
               && !IsSimple(type);
    }

    /// <summary>Тип — «сложный» (тело запроса): не простой и не перечисление.</summary>
    private static bool IsComplex(Type type) =>
        !IsSimple(type) && !type.IsEnum && type != typeof(string);

    private static bool IsSimple(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal)
               || t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(Guid)
               || t == typeof(TimeSpan);
    }

    private static List<(string Name, string Type)> ExtractPathNames(string pattern)
    {
        var names = new List<(string, string)>();
        var i = 0;
        while (i < pattern.Length)
        {
            var open = pattern.IndexOf('{', i);
            if (open < 0)
            {
                break;
            }

            var close = pattern.IndexOf('}', open);
            if (close < 0)
            {
                break;
            }

            var raw = pattern[(open + 1)..close];
            // {id:guid} / {id:long} -> имя и тип из констрейнта.
            var colon = raw.IndexOf(':');
            var name = colon >= 0 ? raw[..colon] : raw;
            var constraint = colon >= 0 ? raw[(colon + 1)..] : "";

            if (name.Length > 0 && name != "*")
            {
                names.Add((name, ConstraintType(constraint)));
            }

            i = close + 1;
        }

        return names;
    }

    private static string ConstraintType(string constraint) => constraint switch
    {
        "int" => "int",
        "long" => "int",
        "guid" => "guid",
        "bool" => "bool",
        "double" or "decimal" or "float" => "number",
        _ => "string"
    };

    private static string NameOf(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string FriendlyType(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;

        // Коллекции: показываем как «string[]», «int[]».
        var item = CollectionItem(t);
        if (item is not null)
        {
            return FriendlyType(item) + "[]";
        }

        return t switch
        {
            _ when t == typeof(int) || t == typeof(long) => "int",
            _ when t == typeof(bool) => "bool",
            _ when t == typeof(double) || t == typeof(float) => "number",
            _ when t == typeof(string) => "string",
            _ when t == typeof(Guid) => "guid",
            // Перечисления — подсказываем «enum», имя не несёт пользы читателю.
            _ when t.IsEnum => "enum",
            _ => NameOf(t).ToLowerInvariant()
        };
    }

    /// <summary>Тип элемента коллекции или null, если это не коллекция строк/чисел.</summary>
    private static Type? CollectionItem(Type type)
    {
        if (type == typeof(string))
        {
            return null;
        }

        if (type.IsArray)
        {
            return type.GetElementType();
        }

        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            if (def == typeof(List<>) || def == typeof(IReadOnlyList<>)
                || def == typeof(IList<>) || def == typeof(IEnumerable<>)
                || def == typeof(HashSet<>))
            {
                return type.GetGenericArguments()[0];
            }
        }

        return null;
    }

    /// <summary>Группа для интерфейса: первый осмысленный сегмент пути.</summary>
    private static string CategoryOf(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length >= 2 && parts[0].Equals("api", StringComparison.OrdinalIgnoreCase))
        {
            return parts[1];
        }

        return "прочее";
    }
}
