using Server.Engines.Craft;
using Server.Engines.Craft.T2A;
using Server.Engines.Harvest;
using Server.Engines.Quests.Hag;
using Server.Items;
using Server.Mobiles;
using Server.Targeting;

namespace Server.Targets
{
    public class BladedItemTarget : Target
    {
        private readonly Item m_Item;

        public BladedItemTarget(Item item) : base(2, false, TargetFlags.None) => m_Item = item;

        protected override void OnTargetOutOfRange(Mobile from, object targeted)
        {
            if (targeted is UnholyBone bone && from.InRange(bone, 12))
            {
                bone.Carve(from, m_Item);
            }
            else
            {
                base.OnTargetOutOfRange(from, targeted);
            }
        }

        protected override void OnTarget(Mobile from, object targeted)
        {
            if (m_Item.Deleted)
            {
                return;
            }

            // With no fletcher's tools, the blade on itself is bowcraft's "make last"
            if (EraPacks.Qol && targeted == m_Item && DefBowFletching.CraftSystem.GetContext(from)?.LastMade is { } lastMade)
            {
                var system = DefBowFletching.CraftSystem;
                system.CreateItem(from, lastMade.ItemType, null, null, lastMade);
                return;
            }

            // Bowcraft is a blade on wood, there are no fletcher's tools
            if (EraPacks.Authentic && targeted is Log or Shaft or Feather)
            {
                if (((Item)targeted).IsChildOf(from.Backpack))
                {
                    from.SendMenu(new BowFletchingMenu(from, null));
                }
                else
                {
                    from.SendLocalizedMessage(1042001); // That must be in your pack for you to use it.
                }
            }
            else if (targeted is ICarvable carvable)
            {
                carvable.Carve(from, m_Item);
            }
            else if (targeted is SwampDragon pet && pet.HasBarding)
            {
                if (!pet.Controlled || pet.ControlMaster != from)
                {
                    from.SendLocalizedMessage(1053022); // You cannot remove barding from a swamp dragon you do not own.
                }
                else
                {
                    pet.HasBarding = false;
                }
            }
            else
            {
                if (targeted is StaticTarget target)
                {
                    var itemID = target.ItemID;

                    if (itemID is 0xD15 or 0xD16) // red mushroom
                    {
                        var player = from as PlayerMobile;

                        var qs = player?.Quest;

                        if (qs is WitchApprenticeQuest)
                        {
                            var obj = qs.FindObjective<FindIngredientObjective>();
                            if (obj?.Completed == false && obj.Ingredient == Ingredient.RedMushrooms)
                            {
                                player.SendLocalizedMessage(1055036); // You slice a red cap mushroom from its stem.
                                obj.Complete();
                                return;
                            }
                        }
                    }
                }

                var system = Lumberjacking.System;
                var def = system.GetDefinition();

                if (!system.GetHarvestDetails(from, m_Item, targeted, out var tileID, out var map, out var loc, out var isLand)
                    || !def.Validate(tileID, isLand))
                {
                    from.SendLocalizedMessage(500494); // You can't use a bladed item on that!
                    return;
                }

                var bank = def.GetBank(map, loc.X, loc.Y);

                if (bank == null)
                {
                    return;
                }

                if (bank.Current < 5)
                {
                    from.SendLocalizedMessage(500493); // There's not enough wood here to harvest.
                }
                else
                {
                    bank.Consume(5, from);

                    var item = new Kindling();

                    if (from.PlaceInBackpack(item))
                    {
                        from.SendLocalizedMessage(500491); // You put some kindling into your backpack.
                        from.SendLocalizedMessage(500492); // An axe would probably get you more wood.
                    }
                    else
                    {
                        from.SendLocalizedMessage(500490); // You can't place any kindling into your backpack!

                        item.Delete();
                    }
                }
            }
        }
    }
}
