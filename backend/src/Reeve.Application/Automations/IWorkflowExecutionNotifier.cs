using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Reeve.Application.Automations;

public interface IWorkflowExecutionNotifier : ReeveWorkflow.Core.Hosting.IWorkflowNodeObserver;
