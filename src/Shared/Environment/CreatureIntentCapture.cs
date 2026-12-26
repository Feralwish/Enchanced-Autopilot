using Barotrauma;
namespace EnhancedAutopilot.Prototype;

internal static class CreatureIntentCapture
{
    public static bool AttackingUs(Character creature,Submarine vessel,Submarine[] connected)
    {
        if(creature.AIController is not EnemyAIController ai ||
            ai.State is not (AIState.Attack or AIState.Aggressive))return false;
        var target=ai.SelectedAiTarget?.Entity;
        return target is Submarine sub && connected.Contains(sub) ||
            target?.Submarine is {} owner && connected.Contains(owner) ||
            target is Character crew && crew.TeamID==vessel.TeamID && crew.Submarine==null;
    }
    public static bool PotentialThreat(EnemyAIController ai)
    {
        if(ai.AttackHumans || ai.AttackRooms)return true;
        foreach(var tag in new[]{Tags.Wall,"engine".ToIdentifier(),Tags.Sonar})
            if(ai.AIParams.GetTargets(tag).Any(target=>target.Priority>0 &&
                target.State is AIState.Attack or AIState.Aggressive))return true;
        return false;
    }
    public static void MissionTargets(HashSet<int> result)
    {
        result.Clear();
        if(GameMain.GameSession==null)return;
        foreach(var mission in GameMain.GameSession.Missions)
        {
            if(mission is MonsterMission hunt && hunt.State==0)
            {
                foreach(var target in hunt.allMonsters)
                    if(!target.DisabledByEvent && !MonsterMission.IsEliminated(target))result.Add(target.ID);
            }
            else if(mission is EliminateTargetsMission eliminate && eliminate.State==0)
            {
                foreach(var target in eliminate.allTargets.OfType<Character>())
                    if(!target.Removed && !target.IsDead)result.Add(target.ID);
            }
        }
    }
}
