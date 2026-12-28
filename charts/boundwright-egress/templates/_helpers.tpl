{{/*
Labels shared by every object in this chart. Kept in one place because ownership is one
concept (docs/architecture/infrastructure-management.md §6): one chart owns the proxy and
its own allow rules, and nothing else edits them.

The selector labels are a separate, immutable subset: a Deployment's selector cannot be
changed after creation, so it must not carry a version.
*/}}
{{- define "boundwright-egress.name" -}}
{{- .Chart.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "boundwright-egress.fullname" -}}
{{- if contains .Chart.Name .Release.Name -}}
{{- .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- printf "%s-%s" .Release.Name .Chart.Name | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}

{{- define "boundwright-egress.selectorLabels" -}}
app.kubernetes.io/name: {{ include "boundwright-egress.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/component: egress-proxy
{{- end -}}

{{- define "boundwright-egress.labels" -}}
{{ include "boundwright-egress.selectorLabels" . }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
helm.sh/chart: {{ printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" }}
{{- with .Values.commonLabels }}
{{ toYaml . }}
{{- end }}
{{- end -}}

{{/*
The chart-owned ACL file that guarantees the include directory is never empty. Squid treats
a glob that matches nothing as a fatal configuration error, so mounting an absent or empty
ConfigMap without this placeholder would crash the proxy instead of leaving it denying.
*/}}
{{- define "boundwright-egress.placeholderAclName" -}}
{{ include "boundwright-egress.fullname" . }}-acl-base
{{- end -}}
{{- define "boundwright-egress.renderedAclName" -}}
{{ include "boundwright-egress.fullname" . }}-acl-profile
{{- end -}}
