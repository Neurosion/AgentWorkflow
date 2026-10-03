using AgentWorkflow.Application;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Application.Context;
using AgentWorkflow.Application.Enforcement.Claiming;
using AgentWorkflow.Application.Enforcement.Submitting;
using AgentWorkflow.Application.Ids;
using AgentWorkflow.Application.Worktrees;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using NSubstitute;

namespace AgentWorkflow.Tests.Application.Enforcement;

// A claim is a submit of the claim action, so ClaimNext is built over a real Submit; a claim creates nothing, so ids and commands are stubs.
internal static class ClaimFactory
{
    public static ClaimNext Create(
        IWorkItemReader reader, IWriter<WorkItemId, WorkItem> writer, IWorkflowRuntime runtime, IActorContext session, TimeProvider time)
    {
        var ops = Substitute.For<IOperationIdSource>();
        var count = 0;
        ops.Next().Returns(_ => new OperationId($"op-{++count}"));
        var submit = new Submit(
            reader, HierarchyOptions.Default, writer,
            new ChildIdReservation(Substitute.For<IChildIdAllocator>(), new IdAllocationOptions { MaxAttempts = 1 }, time, new Random(1)),
            runtime, session, time, ops,
            new CascadePlanner(runtime, HierarchyOptions.Default),
            new TransitionCommands(Substitute.For<ICommandCatalog>(), Substitute.For<ICommandRunner>(), new WorktreeLayout("", "task/{id}", "wt/{id}")));
        return new ClaimNext(reader, submit, runtime, Expiry(reader, writer, runtime, time), session);
    }

    public static ExpireLeases Expiry(IWorkItemReader reader, IWriter<WorkItemId, WorkItem> writer, IWorkflowRuntime runtime, TimeProvider time)
    {
        var ops = Substitute.For<IOperationIdSource>();
        var count = 0;
        ops.Next().Returns(_ => new OperationId($"expire-{++count}"));
        return new ExpireLeases(reader, new ItemContextLoader(reader, HierarchyOptions.Default), writer, runtime, time, ops);
    }
}
