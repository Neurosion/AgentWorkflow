namespace AgentWorkflow.Application.Flows;

// The words a workflow viewer labels, with one plain sentence each. Generic engine terms only: no text names a type, state or role
// of any workflow. A viewer shows a tooltip on a label whose text equals a term exactly.
public static class WorkflowGlossary
{
    public static IReadOnlyList<ExportTerm> Terms { get; } =
    [
        new("Type", "A kind of item the workflow tracks. Each type has its own states and moves."),
        new("State", "A stage an item of a type can be in."),
        new("Move", "A step that takes an item out of a state, usually into another one."),
        new("Role", "A named kind of actor. A move lists the roles allowed to make it."),
        new("Claim", "A move that gives the actor a lease on the item and shows the actor the parts it needs."),
        new("system", "The engine itself. It makes moves that no actor makes by hand."),
        new("Initial", "The state a new item of the type starts in."),
        new("Terminal", "A state an item does not leave. The item is finished there."),
        new("Creates", "A line from a move to a type whose items that move files."),
        new("Runs", "A line from a move to an effect it fires on items of another type."),
        new("Checks", "A line from a move to a guard that reads the state of related items."),
        new("Forward", "A move that goes on toward the end of the type's main path."),
        new("Send back", "A move that returns an item to an earlier stage."),
        new("Pause", "A move that sets the item aside and later returns it to the state it left."),
        new("Ending", "A move that finishes the item early, outside the main path."),
        new("Stay", "A move that leaves the item in the same state."),
        new("From any open state", "Moves with the same trigger and target on nearly every state that can still move on, shown once."),
        new("When", "The submitted value that picks this move."),
        new("If", "Conditions that must hold before the move may happen."),
        new("Before", "Steps that run ahead of the move. A failing step stops the move."),
        new("Do", "Steps that run as part of the move."),
        new("After", "Steps that run once the move has taken effect."),
        new("On", "The kind of event that fires the move."),
        new("Output", "What the actor submits with the move."),
        new("Writes", "The parts of the item that the move stores from its output."),
        new("Lease", "How long a claim holds the item for one actor before it can be taken by another."),
        new("Defined in", "The definition file that holds this workflow."),
        new("Reads", "The parts of the item that the actor sees when holding a claim here."),
        new("Parent reads", "The parts of the parent item that the actor sees when holding a claim here."),
        new("Comes from", "The move or event that leads into the state."),
        new("Created by", "The roles that may file new items of the type."),
        new("Filed under", "The types whose moves file items of this type."),
        new("Starts in", "The state a new item of the type begins in."),
        new("Changes", "What a move does to other items."),
        new("Labels", "Names the engine works out for an item from its own facts and those of related items. They are not states."),
        new("Worked by", "The roles that can claim an item in this state."),
        new("Closes", "The kinds of record that a move in this state marks as dealt with."),
        new("End", "Marks a move that leads to a state an item does not leave."),
        new("Edits", "The parts that a move stores while the item stays in the same state."),
        new("Inherited", "Lines of the definition that add to a move from somewhere else in the file."),
    ];
}
