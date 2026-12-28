namespace Fund.Domain;

// The requester sits out. Any two of the three remaining members form a majority.
public static class Policy
{
    public static void CheckId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 40 ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new RuleViolation("invalid_id");
    }

    private static void CheckMember(string member)
    {
        if (member is not ("Ayu" or "Bima" or "Citra" or "Deni"))
            throw new RuleViolation("unknown_member");
    }

    public static void CheckProposal(Propose p, bool exists)
    {
        CheckId(p.Id);
        CheckMember(p.Member);
        if (p.Amount is <= 0 or > Book.Capacity) throw new RuleViolation("invalid_amount");
        if (exists) throw new RuleViolation("duplicate_grant");
    }

    public static Stage AfterVote(Grant grant, Vote vote, int available)
    {
        CheckMember(vote.Member);
        if (vote.Member == grant.Member) throw new RuleViolation("self_vote");
        if (grant.Stage != Stage.Pending) throw new RuleViolation("closed");
        if (grant.Yes.Contains(vote.Member) || grant.No.Contains(vote.Member))
            throw new RuleViolation("duplicate_vote");
        if (!vote.Yes && grant.No.Length == 1) return Stage.Rejected;
        if (!vote.Yes || grant.Yes.Length == 0) return Stage.Pending;
        if (grant.Amount > available) throw new RuleViolation("insufficient_credits");
        return Stage.Reserved;
    }
}
