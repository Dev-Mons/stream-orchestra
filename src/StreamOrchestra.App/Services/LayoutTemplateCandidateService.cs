using StreamOrchestra.App.Models;

namespace StreamOrchestra.App.Services;

public sealed class LayoutTemplateCandidateService
{
    public IReadOnlyList<LayoutPreset> GetTemplatesForSlotCountOrTemporary(
        IReadOnlyList<LayoutPreset> templates, int count)
    {
        if (count is < 1 or > 16) return [];
        var matches = GetTemplatesForSlotCount(templates, count).Where(t => t.Slots.Count == count).ToArray();
        return matches.Length > 0 ? matches : [RuntimeLayout.Grid(count)];
    }

    /// <summary>직접 전환용 후보: 슬롯 수와 이름 순으로 정렬된 모든 템플릿.</summary>
    public IReadOnlyList<LayoutPreset> GetAllTemplates(IReadOnlyList<LayoutPreset> templates)
    {
        if (templates.Count == 0)
        {
            return [];
        }

        // 직접 전환의 실제 용량은 렌더러가 사용하는 Slots.Count가 기준이다.
        return templates
            .OrderBy(template => template.Slots.Count)
            .ThenBy(template => template.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>화면 추가용 후보: 현재 보이는 슬롯 수 + 1개짜리 템플릿.</summary>
    public IReadOnlyList<LayoutPreset> GetCandidates(
        IReadOnlyList<LayoutPreset> templates,
        int currentVisibleSlotCount)
    {
        return GetTemplatesForSlotCount(templates, currentVisibleSlotCount + 1);
    }

    /// <summary>지정한 슬롯 수와 정확히 일치하는 템플릿. 화면 제거(N-1) 시에도 동일 규칙을 재사용한다.</summary>
    public IReadOnlyList<LayoutPreset> GetTemplatesForSlotCount(
        IReadOnlyList<LayoutPreset> templates,
        int targetSlotCount)
    {
        if (templates.Count == 0 || targetSlotCount <= 0)
        {
            return [];
        }

        return templates
            .Where(template => template.EffectiveSlotCount == targetSlotCount)
            .OrderBy(template => template.EffectiveSlotCount)
            .ThenBy(template => template.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
