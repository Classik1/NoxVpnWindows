namespace Nox.Domain;

public static class CorePlan
{
    public static IReadOnlyList<string> For(ProxyLink link, UserSettings settings)
    {
        var first = settings.Core switch
        {
            CorePreference.Auto => link.SupportsHiddify ? "Hiddify" : "Xray",
            CorePreference.Hiddify => "Hiddify",
            CorePreference.Xray => "Xray",
            CorePreference.SingBox => "sing-box",
            _ => throw new NoxException("Неизвестное ядро.")
        };
        if (first == "sing-box" && !link.SupportsFallback)
            throw new NoxException("Обычный sing-box не поддерживает параметры этого конфига. Выберите Hiddify или Xray.");
        if (first == "Hiddify" && !link.SupportsHiddify)
            throw new NoxException("Параметры gRPC authority/multiMode или Reality pqv требуют Xray. Выберите Авто или Xray.");
        var result = new List<string> { first };
        if (settings.AutomaticFallback)
        {
            foreach (var core in new[] { "Hiddify", "Xray", "sing-box" })
                if (!result.Contains(core) && (core != "sing-box" || link.SupportsFallback) &&
                    (core != "Hiddify" || link.SupportsHiddify)) result.Add(core);
        }
        return result;
    }
}
