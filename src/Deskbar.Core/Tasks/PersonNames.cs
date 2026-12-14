using System.Collections.Concurrent;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// PEOPLE'S NAMES FOR THE TASKS MADE FROM GITHUB THREADS (Deskbar task a9ade916). A task the inbox or the Start a Deskbar task
// button makes used to name people by their GitHub login only ("Assigned to your Claude by sagharadzemaiko."), and the
// person asked for their names. GitHub's issue lists carry the login and never the profile name, so the name is one more
// call per person (GitHubCli.NameOf: `gh api users/<login> --jq .name`). This class keeps the answers for the life of the
// app, so a colleague who hands over work every day costs one call, not one per task.
//
// WHAT IS KEPT: an answer, also "this person has no name on their profile" (None), because that is a fact and asking again
// would give the same. A FAILED call is not kept (the traps file: never cache a lookup failure that can succeed later), so
// the next take asks again; meanwhile the description names the login, as it always did.
//
// THREADS: Learn runs its calls on whatever thread the delegate answers on, and Of is read on the UI thread, so the map is
// a ConcurrentDictionary. Logins are case-insensitive on GitHub, and so is the map.
public sealed class PersonNames(Func<string, Task<Result<Maybe<string>>>> ask)
{
    readonly ConcurrentDictionary<string, Maybe<string>> known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The profile name of <paramref name="login"/> if it was learnt and the profile has one; None otherwise.</summary>
    public Maybe<string> Of(string login) => known.TryGetValue(login, out var name) ? name : Maybe<string>.None;

    /// <summary>Whether every non-empty login has an answer already, so a take needs no call before it.</summary>
    public bool Knows(IEnumerable<string> logins) => logins.Where(login => login.Length > 0).All(known.ContainsKey);

    /// <summary>
    /// Asks GitHub for the logins not known yet, all at once, and keeps each answer. Never fails: a login whose call
    /// failed simply stays unknown, and <see cref="Of"/> answers None for it.
    /// </summary>
    public Task Learn(IEnumerable<string> logins) =>
        Task.WhenAll(logins
            .Where(login => login.Length > 0 && !known.ContainsKey(login))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(async login => (await ask(login)).Tap(name => known[login] = name)));
}
