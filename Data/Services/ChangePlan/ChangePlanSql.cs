/* In the name of God, the Merciful, the Compassionate */

#nullable enable

using System;
using System.Linq;
using System.Text;

namespace SQLTriage.Data.Services.ChangePlan;

/// <summary>
/// The .sql written beside the change plan PDF (R7, section 6). Every line that is not a step's own statement is a
/// comment, a BLOCKED step's statement included, and each rollback is commented out: running the file runs the plan's
/// statements and nothing else. SQLTriage never runs it (I3). Words come from <see cref="ChangePlanText"/>.
/// </summary>
public static class ChangePlanSql
{
    private const string Nl = "\r\n";

    /// <summary>Each line of <paramref name="text"/> as a T-SQL comment.</summary>
    internal static string Comment(string text) =>
        string.Join(Nl, text.Replace("\r\n", "\n").Split('\n').Select(l => l.StartsWith("--", StringComparison.Ordinal) ? l : "-- " + l));

    public static string Render(ChangePlanDocument doc)
    {
        var sb = new StringBuilder();
        sb.Append(Comment(ChangePlanText.Title(doc.Server))).Append(Nl);
        sb.Append(Comment(ChangePlanText.ScriptHeader)).Append(Nl);
        sb.Append(Comment(ChangePlanText.SourceLine(doc.AuditUtc))).Append(Nl);
        sb.Append(Comment(ChangePlanText.LabelGenerated + ": " + ChangePlanText.Utc(doc.GeneratedUtc))).Append(Nl);
        if (doc.PlanId is { } id) sb.Append(Comment(SQLTriage.Data.Services.ChangeVerification.ChangeVerificationText.PlanIdLine(id))).Append(Nl);
        foreach (var stage in doc.Steps.GroupBy(s => s.Stage).OrderBy(g => g.Key))
        {
            sb.Append(Nl).Append(Comment(new string('=', 60))).Append(Nl);
            sb.Append(Comment(ChangePlanText.StageHeading(stage.Key))).Append(Nl);
            sb.Append(Comment(new string('=', 60))).Append(Nl);
            foreach (var step in stage)
            {
                sb.Append(Nl).Append(Comment(ChangePlanText.StepLine(step.Number, step.Fix.Target, step.CheckId))).Append(Nl);
                sb.Append(Comment(ChangePlanText.RiskLine(step.Fix.Risk, step.Fix.Disruption))).Append(Nl);
                foreach (var p in step.PreChecks)
                    sb.Append(Comment($"{ChangePlanText.ColCheck}: {ChangePlanText.PreCheckName(p.Precondition.Kind)}. {ChangePlanText.ColExpected}: {p.Precondition.Expected}. "
                        + $"{ChangePlanText.ColValueRead}: {p.Value}{(p.Note is null ? "" : " (" + p.Note + ")")}. "
                        + $"{(p.ReadAtUtc is { } at ? ChangePlanText.Utc(at) : "")} {(p.Pass ? ChangePlanText.Pass : ChangePlanText.Fail)}")).Append(Nl);
                var failed = step.PreChecks.Count(p => !p.Pass);
                if (failed > 0) sb.Append(Comment(ChangePlanText.PreCheckFailedLine(failed))).Append(Nl);
                if (step.BlockedReason is { } why)
                {
                    sb.Append(Comment(ChangePlanText.BlockedLine(why))).Append(Nl);
                    sb.Append(Comment(step.Statement)).Append(Nl);
                }
                else
                {
                    sb.Append(step.Statement.Replace("\r\n", "\n").Replace("\n", Nl)).Append(Nl).Append("GO").Append(Nl);
                }
                sb.Append(Comment(ChangePlanText.RollbackNotRun)).Append(Nl);
                sb.Append(Comment(ChangePlanText.ColCapturedValue + ": " + ChangePlanBuilder.CapturedValue(step))).Append(Nl);
                sb.Append(Comment(step.Fix.Rollback ?? "")).Append(Nl);
            }
        }
        if (doc.Steps.Count == 0) sb.Append(Nl).Append(Comment(ChangePlanText.NothingInSection)).Append(Nl);
        return sb.ToString();
    }
}
