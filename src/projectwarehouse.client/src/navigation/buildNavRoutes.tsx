import React from "react";
import type {PermissionName} from "@/api/types.gen";
import ProtectedRoute from "@/components/ProtectedRoute/ProtectedRoute.tsx";
import PageTitle from "@/components/PageTitle.tsx";
import NavRedirect from "./NavRedirect.tsx";
import {mainNavBlocks} from "./mainNavConfig.tsx";
import type {NavModule, PageComponent, SectionConfig} from "./navSection.ts";

function pageRoute(
  path: string,
  title: string,
  Page: PageComponent,
  requiredPermission?: PermissionName | PermissionName[],
  requiredFeature?: NavModule["requiredFeature"],
) {
  return (
    <ProtectedRoute
      key={path}
      path={path}
      requiredPermission={requiredPermission}
      requiredFeature={requiredFeature}
      element={
        <PageTitle title={title}>
          <Page />
        </PageTitle>
      }
    />
  );
}

function redirectRoute(
  path: string,
  sections: SectionConfig[],
  requiredFeature?: NavModule["requiredFeature"],
) {
  return (
    <ProtectedRoute
      key={path}
      path={path}
      requiredFeature={requiredFeature}
      element={<NavRedirect sections={sections} basePath={path} />}
    />
  );
}

function sectionRoutes(
  sections: SectionConfig[],
  parentPath: string,
  requiredFeature?: NavModule["requiredFeature"],
): React.ReactElement[] {
  return sections.flatMap((s) => {
    const path = `${parentPath}/${s.path}`;
    const own = s.component
      ? [pageRoute(path, s.label, s.component, s.requiredPermission, requiredFeature)]
      : s.children
        ? [redirectRoute(path, s.children, requiredFeature)]
        : [];
    // Subroutes carry no permission of their own and show the section's label until the page sets a title.
    const subroutes = (s.subroutes ?? []).map((sr) =>
      pageRoute(`${path}/${sr.path}`, s.label, sr.component, undefined, requiredFeature),
    );
    return [
      ...own,
      ...subroutes,
      ...(s.children ? sectionRoutes(s.children, path, requiredFeature) : []),
    ];
  });
}

function moduleRoutes({basePath, sections, requiredFeature}: NavModule): React.ReactElement[] {
  return [
    ...(basePath ? [redirectRoute(basePath, sections, requiredFeature)] : []),
    ...sectionRoutes(sections, basePath, requiredFeature),
  ];
}

/** Every route the sidebar links to, as `ProtectedRoute` markers for `ProtectedRoutes`. */
export function buildNavRoutes(): React.ReactElement[] {
  return mainNavBlocks.flat().flatMap((node) => moduleRoutes(node.module));
}
