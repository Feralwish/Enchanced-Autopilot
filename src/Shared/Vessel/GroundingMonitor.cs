using System.Numerics;
namespace EnhancedAutopilot.Prototype;
internal sealed class GroundingMonitor
{
    public bool Pending {get;private set;}
    private float age,stillTime;
    private Vector2 stillOrigin;
    public void Reset(){Pending=false;age=stillTime=0;}
    public bool Impact(bool terrain,Vector2 pointFromCenter,Vector2 supportNormal,Vector2 relativeVelocity)
    {
        if(!terrain || !GeometrySweep.Finite(pointFromCenter) || !GeometrySweep.Finite(supportNormal) || !GeometrySweep.Finite(relativeVelocity) ||
            supportNormal.Y<.6f || pointFromCenter.Y>=0 || relativeVelocity.Y>=-1 || Vector2.Dot(relativeVelocity,-supportNormal)<3)return false;
        // A second independent impact starts a new observation window.
        // Repeated contacts must not erase time already spent immobile.
        Pending=true;
        age=0;
        return true;
    }
    public bool Update(float dt,bool supported,Vector2 position,Vector2 velocity)
    {
        if(!Pending)return false;
        if(!float.IsFinite(dt) || dt<=0 || !GeometrySweep.Finite(position) || !GeometrySweep.Finite(velocity)){Reset();return false;}
        dt=Math.Min(dt,.1f);age+=dt;
        if(age>12){Reset();return false;}
        if(!supported || velocity.LengthSquared()>.04f){stillTime=0;return false;}
        if(stillTime==0)stillOrigin=position;
        if(Vector2.DistanceSquared(position,stillOrigin)>.25f){stillTime=0;return false;}
        stillTime+=dt;
        if(stillTime<2)return false;
        Reset();return true;
    }
}
