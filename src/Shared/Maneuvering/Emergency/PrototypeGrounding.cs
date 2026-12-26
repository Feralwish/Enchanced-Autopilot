using Context = EnhancedAutopilot.Prototype.PrototypeRuntime.Context;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics.Dynamics;
using FarseerPhysics.Dynamics.Contacts;
using Microsoft.Xna.Framework;
namespace EnhancedAutopilot.Prototype;
internal static partial class EmergencyController
{
    private static bool GroundFixture(Fixture fixture)=>fixture.Body.BodyType==FarseerPhysics.BodyType.Static &&
        fixture.UserData is Voronoi2.VoronoiCell {IsDestructible:false};
    internal static void GroundCollision(Submarine body,Fixture own,Fixture other,Contact contact,bool accepted)
    {
        if(!PrototypeRuntime.IsAuthority || !accepted || !GroundFixture(other) || !PrototypeRuntime.IsCurrentLevel)return;
        foreach(var c in PrototypeRuntime.ActiveContexts)
        {
            if(c.Owner is not {} helm || !PrototypeRuntime.Selected(helm) || !c.Connected.Contains(body))continue;
            contact.GetWorldManifold(out var normal,out var points);
            if(contact.FixtureA.Body==own.Body)normal=-normal;
            var center=FarseerPhysics.ConvertUnits.ToSimUnits(body.WorldPosition);
            if(c.Grounding.Impact(true,GameVector.Num(points[0]-center),GameVector.Num(normal),GameVector.Num(own.Body.LinearVelocity-other.Body.LinearVelocity)))c.ImpactVessel=body;
        }
    }
    internal static void GroundUpdate(Submarine body,float dt)
    {
        if(!PrototypeRuntime.IsAuthority || !PrototypeRuntime.IsCurrentLevel)return;
        foreach(var pair in PrototypeRuntime.ActiveVessels)
        {
            var c=pair.Value;
            if(!c.Grounding.Pending || c.ImpactVessel!=body)continue;
            if(c.Owner is not {} helm || !PrototypeRuntime.Selected(helm)){c.Grounding.Reset();continue;}
            if(!c.Grounding.Update(dt,HasGroundSupport(body),GameVector.Num(FarseerPhysics.ConvertUnits.ToSimUnits(pair.Key.WorldPosition)),GameVector.Num(pair.Key.Velocity)))continue;
            // The flooding hold already requires an explicit restart. Do not
            // discard its destination when the hull subsequently settles.
            if(c.Descent.Confirmed)continue;
            PrototypeRuntime.StopAtCurrent(helm,c,pair.Key,"Emergency hold: strong bottom impact and sustained loss of movement");
        }
    }
#if SERVER
    internal static bool CanRequestNetworkMode(Steering terminal,bool freshAfterStop)
    {
        if(terminal.ControlledSub is not {} vessel)return false;
        return !PrototypeRuntime.TryContext(vessel,out var c) || !c.EmergencyStopped ||
            MissionNavigation.CanReleaseEmergency(freshAfterStop,vessel,HasGroundSupport);
    }
#endif
    internal static bool HasGroundSupport(Submarine body)
    {
        for(var edge=body.PhysicsBody.FarseerBody.ContactList;edge!=null;edge=edge.Next)
        {
            var contact=edge.Contact;
            if(!contact.Enabled || !contact.IsTouching)continue;
            bool ownA=contact.FixtureA.Body==body.PhysicsBody.FarseerBody;
            var other=ownA?contact.FixtureB:contact.FixtureA;
            if(!GroundFixture(other))continue;
            contact.GetWorldManifold(out var normal,out var points);
            if(ownA)normal=-normal;
            if(normal.Y>=.6f && points[0].Y<FarseerPhysics.ConvertUnits.ToSimUnits(body.WorldPosition.Y))return true;
        }
        return false;
    }
}
