namespace Courtyard.Core.Common;

public interface IRequestConditionSpelling
{
    string Namespace();

    string Spell(string shape, string value);
}