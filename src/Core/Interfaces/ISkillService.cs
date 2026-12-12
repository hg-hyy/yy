using Core.Models;

namespace Core.Interfaces;

public interface ISkillService
{
    string BuildSkillContext(IEnumerable<string> skillIds);
    Task<string> ExecuteDynamicSkillAsync(SkillModel skill, string toolArgs, IStudioInterface studioInterface, IStorageService storage);
}
